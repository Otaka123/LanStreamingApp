using System.IO;
using System.Net;
using System.Text;
using LanScreenStreaming.Core.Client;
using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Protocol;
using LanScreenStreaming.Core.Server;
using LanScreenStreaming.Core.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Tests for the media endpoint negotiation contract (Phase 1, P1-02): the
/// additive <see cref="StreamConfigPacket"/> media fields, the new
/// <see cref="MediaReadyPacket"/>, and the end-to-end handshake under both
/// <see cref="TransportMode.Tcp"/> and <see cref="TransportMode.Rtp"/>.
/// </summary>
public class MediaNegotiationTests
{
    private static string PayloadJson<T>(PacketType type, T payload)
    {
        var bytes = PacketSerializer.Serialize(type, payload);
        using var ms = new MemoryStream(bytes);
        var packet = PacketSerializer.DeserializeAsync(ms).GetAwaiter().GetResult();
        return Encoding.UTF8.GetString(packet.Payload);
    }

    private static T RoundTrip<T>(PacketType type, T payload)
    {
        var bytes = PacketSerializer.Serialize(type, payload);
        using var ms = new MemoryStream(bytes);
        var packet = PacketSerializer.DeserializeAsync(ms).GetAwaiter().GetResult();
        return PacketSerializer.DeserializePayload<T>(packet)!;
    }

    // ----- Contract: StreamConfigPacket -------------------------------------

    [Fact]
    public void StreamConfig_TcpShape_OmitsMediaFields_AndRoundTrips()
    {
        var config = new StreamConfigPacket
        {
            Width = 1920,
            Height = 1080,
            Framerate = 30,
            Bitrate = 5_000_000,
            Codec = "H.264"
        };

        var json = PayloadJson(PacketType.StreamConfig, config);

        // The legacy TCP path must stay wire-compatible: no media fields emitted.
        Assert.DoesNotContain("transport", json);
        Assert.DoesNotContain("mediaPort", json);
        Assert.DoesNotContain("payloadType", json);
        Assert.DoesNotContain("ssrc", json);
        Assert.DoesNotContain("packetizationMode", json);

        var restored = RoundTrip(PacketType.StreamConfig, config);
        Assert.Equal(1920, restored.Width);
        Assert.Equal(1080, restored.Height);
        Assert.Null(restored.Transport);
        Assert.Null(restored.MediaPort);
        Assert.Null(restored.PayloadType);
        Assert.Null(restored.Ssrc);
        Assert.Null(restored.PacketizationMode);
    }

    [Fact]
    public void StreamConfig_RtpShape_RoundTripsMediaFields()
    {
        var config = new StreamConfigPacket
        {
            Width = 1280,
            Height = 720,
            Framerate = 60,
            Bitrate = 8_000_000,
            Codec = "H.264",
            Transport = TransportMode.Rtp,
            MediaPort = 40000,
            PayloadType = 96,
            Ssrc = 0xDEADBEEF,
            PacketizationMode = 1
        };

        var json = PayloadJson(PacketType.StreamConfig, config);
        Assert.Contains("\"transport\":\"Rtp\"", json);
        Assert.Contains("\"mediaPort\":40000", json);
        Assert.Contains("\"payloadType\":96", json);
        Assert.Contains("\"packetizationMode\":1", json);

        var restored = RoundTrip(PacketType.StreamConfig, config);
        Assert.Equal(TransportMode.Rtp, restored.Transport);
        Assert.Equal(40000, restored.MediaPort);
        Assert.Equal(96, restored.PayloadType);
        Assert.Equal(0xDEADBEEFu, restored.Ssrc);
        Assert.Equal(1, restored.PacketizationMode);
    }

    [Fact]
    public void MediaReady_RoundTrips_ThroughSerializer()
    {
        var restored = RoundTrip(PacketType.MediaReady, new MediaReadyPacket { ViewerUdpPort = 51234 });

        Assert.Equal(51234, restored.ViewerUdpPort);
    }

    // ----- Handshake: both modes --------------------------------------------

    [Fact]
    public async Task Handshake_TcpMode_NegotiatesNoMediaPlane()
    {
        var sessionManager = new SessionManager(NullLogger<SessionManager>.Instance, NullLoggerFactory.Instance);
        var server = new StreamServer(sessionManager, NullLogger<StreamServer>.Instance)
        {
            TlsCertificate = TestCertificates.Create()
        };
        var client = new StreamClient(NullLogger<StreamClient>.Instance);

        try
        {
            await server.StartAsync(IPAddress.Loopback, 0, string.Empty, 640, 360, 30, 2_000_000,
                TransportMode.Tcp);
            var port = ((IPEndPoint)server.LocalEndPoint!).Port;

            await client.ConnectAsync("127.0.0.1", port);

            Assert.NotNull(client.StreamConfig);
            Assert.Null(client.StreamConfig!.Transport);
            Assert.Null(client.MediaLocalPort);
            Assert.Null(sessionManager.GetAllSessions().First().ViewerUdpPort);
        }
        finally
        {
            client.Dispose();
            await server.StopAsync();
            server.Dispose();
            sessionManager.Dispose();
        }
    }

    [Fact]
    public async Task Handshake_RtpMode_NegotiatesMediaPlane_AndServerLearnsViewerPort()
    {
        var sessionManager = new SessionManager(NullLogger<SessionManager>.Instance, NullLoggerFactory.Instance);
        var server = new StreamServer(sessionManager, NullLogger<StreamServer>.Instance)
        {
            TlsCertificate = TestCertificates.Create()
        };
        var client = new StreamClient(NullLogger<StreamClient>.Instance);

        try
        {
            await server.StartAsync(IPAddress.Loopback, 0, string.Empty, 640, 360, 30, 2_000_000,
                TransportMode.Rtp);
            var port = ((IPEndPoint)server.LocalEndPoint!).Port;

            await client.ConnectAsync("127.0.0.1", port);

            Assert.NotNull(client.StreamConfig);
            Assert.Equal(TransportMode.Rtp, client.StreamConfig!.Transport);
            Assert.Equal((int?)Rtp.DefaultPayloadType, client.StreamConfig.PayloadType);
            Assert.Equal(1, client.StreamConfig.PacketizationMode);
            Assert.True(client.StreamConfig.Ssrc is > 0);
            Assert.True(client.MediaLocalPort is > 0);

            // The server processes MediaReady asynchronously; wait for it to learn
            // the viewer's UDP endpoint.
            var session = await WaitForSessionWithViewerPortAsync(sessionManager, client.MediaLocalPort!.Value);
            Assert.Equal(client.MediaLocalPort.Value, session.ViewerUdpPort);
        }
        finally
        {
            client.Dispose();
            await server.StopAsync();
            server.Dispose();
            sessionManager.Dispose();
        }
    }

    private static async Task<ClientSession> WaitForSessionWithViewerPortAsync(
        SessionManager sessionManager, int expectedPort)
    {
        for (var i = 0; i < 100; i++)
        {
            var match = sessionManager.GetAllSessions().FirstOrDefault(s => s.ViewerUdpPort == expectedPort);
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("Server did not record the viewer's UDP media port");
    }
}
