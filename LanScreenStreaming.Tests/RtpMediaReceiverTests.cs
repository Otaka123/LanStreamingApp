using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Tests for the RTP media receiver (Phase 1, P1-06): loopback reassembly into
/// decodable access units and keyframe-request signalling after packet loss.
/// </summary>
public class RtpMediaReceiverTests
{
    private const uint Ssrc = 0x0A0B0C0D;

    private static byte[] AnnexB(params byte[][] nals)
    {
        using var ms = new MemoryStream();
        foreach (var nal in nals)
        {
            ms.Write(new byte[] { 0x00, 0x00, 0x00, 0x01 });
            ms.Write(nal);
        }
        return ms.ToArray();
    }

    private static byte[] Nal(byte header, int payloadLength)
    {
        var nal = new byte[1 + payloadLength];
        nal[0] = header;
        for (var i = 0; i < payloadLength; i++)
        {
            nal[i + 1] = (byte)(i & 0xFF);
        }
        return nal;
    }

    private static (UdpClient socket, int port) BindReceiver()
    {
        var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (socket, ((IPEndPoint)socket.Client.LocalEndPoint!).Port);
    }

    [Fact]
    public async Task ReceiveLoop_ReassemblesAccessUnit_AndMarksKeyframe()
    {
        var (receiverSocket, port) = BindReceiver();
        using var _ = receiverSocket;

        await using var receiver = new RtpMediaReceiver(receiverSocket, NullLogger.Instance, Ssrc);

        var tcs = new TaskCompletionSource<EncodedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.AccessUnitReceived += frame => tcs.TrySetResult(frame);
        await receiver.StartAsync();

        var au = AnnexB(Nal(0x67, 20), Nal(0x65, 4000)); // SPS + large IDR => FU-A
        var packetizer = new RtpPacketizer(Ssrc, Rtp.DefaultPayloadType, Rtp.DefaultMaxPayloadSize, 0);

        using var sender = new UdpClient(AddressFamily.InterNetwork);
        var endpoint = new IPEndPoint(IPAddress.Loopback, port);
        foreach (var packet in packetizer.Packetize(au, 90_000))
        {
            await sender.SendAsync(packet, packet.Length, endpoint);
        }

        var completed = await WaitAsync(tcs.Task, TimeSpan.FromSeconds(5));
        Assert.Equal(au, completed.Data);
        Assert.True(completed.IsKeyframe, "An access unit containing an IDR must be marked as a keyframe");
        Assert.True(receiver.Statistics.CompletedAccessUnits >= 1);
    }

    [Fact]
    public async Task LostPacket_TriggersKeyframeRequest()
    {
        var (receiverSocket, port) = BindReceiver();
        using var _ = receiverSocket;

        await using var receiver = new RtpMediaReceiver(receiverSocket, NullLogger.Instance, Ssrc);

        var keyframeRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.KeyframeRequested += () => keyframeRequested.TrySetResult();
        await receiver.StartAsync();

        var au = AnnexB(Nal(0x65, 6000)); // multiple FU-A fragments
        var packetizer = new RtpPacketizer(Ssrc, Rtp.DefaultPayloadType, Rtp.DefaultMaxPayloadSize, 0);
        var packets = packetizer.Packetize(au, 90_000);
        Assert.True(packets.Count >= 3);

        using var sender = new UdpClient(AddressFamily.InterNetwork);
        var endpoint = new IPEndPoint(IPAddress.Loopback, port);

        // Deliver the first and last fragment only: the middle ones are "lost",
        // leaving the access unit incomplete and requiring a fresh keyframe.
        await sender.SendAsync(packets[0], packets[0].Length, endpoint);
        await sender.SendAsync(packets[^1], packets[^1].Length, endpoint);

        await WaitAsync(keyframeRequested.Task, TimeSpan.FromSeconds(5));

        Assert.True(receiver.KeyframeNeeded);
        Assert.True(receiver.Statistics.Lost >= 1);
    }

    [Fact]
    public async Task MalformedDatagram_IsIgnored_AndDoesNotStopTheLoop()
    {
        var (receiverSocket, port) = BindReceiver();
        using var _ = receiverSocket;

        await using var receiver = new RtpMediaReceiver(receiverSocket, NullLogger.Instance, Ssrc);

        var tcs = new TaskCompletionSource<EncodedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.AccessUnitReceived += frame => tcs.TrySetResult(frame);
        await receiver.StartAsync();

        using var sender = new UdpClient(AddressFamily.InterNetwork);
        var endpoint = new IPEndPoint(IPAddress.Loopback, port);

        // A truncated datagram must be counted and dropped, not crash the receiver.
        await sender.SendAsync(new byte[] { 0x80, 0x60, 0x00 }, 3, endpoint);

        var au = AnnexB(Nal(0x65, 64));
        var packetizer = new RtpPacketizer(Ssrc, Rtp.DefaultPayloadType, Rtp.DefaultMaxPayloadSize, 0);
        foreach (var packet in packetizer.Packetize(au, 90_000))
        {
            await sender.SendAsync(packet, packet.Length, endpoint);
        }

        var completed = await WaitAsync(tcs.Task, TimeSpan.FromSeconds(5));
        Assert.Equal(au, completed.Data);
        Assert.Equal(1, receiver.Statistics.Malformed);
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, TimeSpan timeout)
    {
        await WaitAsync((Task)task, timeout);
        return await task;
    }

    private static async Task WaitAsync(Task task, TimeSpan timeout)
    {
        var finished = await Task.WhenAny(task, Task.Delay(timeout));
        if (finished != task)
        {
            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:N0}s");
        }

        await task;
    }
}
