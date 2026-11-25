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
/// Tests for the per-viewer RTP media sender (Phase 1, P1-05): loopback send and
/// reassembly, producer isolation under a burst, and safe disposal.
/// </summary>
public class RtpMediaSenderTests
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

    [Fact]
    public async Task SendAccessUnit_Loopback_IsReceivedAndReassembles()
    {
        using var viewerSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var viewerPort = ((IPEndPoint)viewerSocket.Client.LocalEndPoint!).Port;

        await using var sender = new RtpMediaSender(IPAddress.Loopback, viewerPort, Ssrc, NullLogger.Instance);

        var au = AnnexB(Nal(0x65, 4000)); // large NAL => multiple FU-A packets
        await sender.SendAccessUnitAsync(new EncodedFrame
        {
            Data = au,
            IsKeyframe = true,
            Timestamp = 1000,
            FrameNumber = 1
        });

        var receiver = new RtpReceiver();
        var completed = new List<byte[]>();
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (completed.Count == 0 && DateTime.UtcNow < deadline)
        {
            var receiveTask = viewerSocket.ReceiveAsync();
            var finished = await Task.WhenAny(receiveTask, Task.Delay(500));
            if (finished != receiveTask)
            {
                continue;
            }

            var datagram = (await receiveTask).Buffer;
            completed.AddRange(receiver.Process(datagram));
        }

        var result = Assert.Single(completed);
        Assert.Equal(au, result);
    }

    [Fact]
    public async Task BurstOfAccessUnits_DoesNotBlockTheProducer()
    {
        using var viewerSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var viewerPort = ((IPEndPoint)viewerSocket.Client.LocalEndPoint!).Port;

        await using var sender = new RtpMediaSender(IPAddress.Loopback, viewerPort, Ssrc, NullLogger.Instance);

        var frame = new EncodedFrame
        {
            Data = AnnexB(Nal(0x65, 4000)),
            IsKeyframe = true,
            Timestamp = 100_000,
            FrameNumber = 1
        };

        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 500; i++)
        {
            frame.Timestamp += 333_333; // ~33 ms of 100 ns ticks
            await sender.SendAccessUnitAsync(frame);
        }
        stopwatch.Stop();

        // The send path is queue-only from the producer's perspective, so a burst
        // must never stall the caller regardless of the viewer's pace.
        Assert.True(stopwatch.ElapsedMilliseconds < 2000,
            $"Producer was stalled for {stopwatch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task DisposedSender_SendIsSafe_AndDoesNotThrow()
    {
        using var viewerSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var viewerPort = ((IPEndPoint)viewerSocket.Client.LocalEndPoint!).Port;

        var sender = new RtpMediaSender(IPAddress.Loopback, viewerPort, Ssrc, NullLogger.Instance);
        await sender.DisposeAsync();

        // After disposal, a send is a safe no-op; a closed destination must never
        // propagate back into the capture/encode pipeline.
        await sender.SendAccessUnitAsync(new EncodedFrame
        {
            Data = AnnexB(Nal(0x65, 10)),
            IsKeyframe = true,
            Timestamp = 1
        });
    }
}
