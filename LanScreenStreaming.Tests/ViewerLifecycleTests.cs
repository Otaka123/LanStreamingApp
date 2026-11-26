using System.Net;
using System.Net.NetworkInformation;
using LanScreenStreaming.Core.Client;
using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Protocol;
using LanScreenStreaming.Core.Server;
using LanScreenStreaming.Core.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Tests for viewer lifecycle across both media planes (Phase 1, P1-07):
/// connect/disconnect/reconnect cycles, presenter shutdown with connected
/// viewers, and the requirement that no UDP port survives a disconnect.
/// </summary>
public class ViewerLifecycleTests
{
    [Fact]
    public async Task RtpMode_Reconnect_ReleasesThePreviousMediaPort_AndRenegotiates()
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
            await WaitForStateAsync(client, ConnectionState.Streaming, TimeSpan.FromSeconds(10));

            var firstMediaPort = client.MediaLocalPort!.Value;
            var firstSsrc = client.StreamConfig!.Ssrc!.Value;
            Assert.True(firstMediaPort > 0);
            Assert.True(firstSsrc > 0);

            await client.DisconnectAsync("cycle 1");
            Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);

            // The media socket must be released, not merely detached, before the
            // reconnect binds a new one.
            await WaitForUdpPortReleasedAsync(firstMediaPort);
            await WaitForActiveSessionsAsync(sessionManager, 0);

            await client.ConnectAsync("127.0.0.1", port);
            await WaitForStateAsync(client, ConnectionState.Streaming, TimeSpan.FromSeconds(10));

            Assert.True(client.MediaLocalPort is > 0);
            Assert.True(client.StreamConfig!.Ssrc is > 0);
            Assert.NotEqual(firstSsrc, client.StreamConfig.Ssrc!.Value);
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
    public async Task RtpMode_PresenterStop_DisconnectsAllViewers_AndReleasesMediaPorts()
    {
        var sessionManager = new SessionManager(NullLogger<SessionManager>.Instance, NullLoggerFactory.Instance);
        var server = new StreamServer(sessionManager, NullLogger<StreamServer>.Instance)
        {
            TlsCertificate = TestCertificates.Create()
        };
        var viewerA = new StreamClient(NullLogger<StreamClient>.Instance);
        var viewerB = new StreamClient(NullLogger<StreamClient>.Instance);

        try
        {
            await server.StartAsync(IPAddress.Loopback, 0, string.Empty, 640, 360, 30, 2_000_000,
                TransportMode.Rtp);
            var port = ((IPEndPoint)server.LocalEndPoint!).Port;

            await viewerA.ConnectAsync("127.0.0.1", port);
            await viewerB.ConnectAsync("127.0.0.1", port);
            await WaitForStateAsync(viewerA, ConnectionState.Streaming, TimeSpan.FromSeconds(10));
            await WaitForStateAsync(viewerB, ConnectionState.Streaming, TimeSpan.FromSeconds(10));

            var portA = viewerA.MediaLocalPort!.Value;
            var portB = viewerB.MediaLocalPort!.Value;
            Assert.Equal(2, sessionManager.ActiveSessionCount);

            await server.StopAsync();

            // Presenter shutdown tears every session down (stopping its UDP sender)
            // and tells each viewer to stop.
            Assert.Equal(0, sessionManager.ActiveSessionCount);
            await WaitForStateAsync(viewerA, ConnectionState.Disconnected, TimeSpan.FromSeconds(10));
            await WaitForStateAsync(viewerB, ConnectionState.Disconnected, TimeSpan.FromSeconds(10));

            await WaitForUdpPortReleasedAsync(portA);
            await WaitForUdpPortReleasedAsync(portB);
        }
        finally
        {
            viewerA.Dispose();
            viewerB.Dispose();
            await server.StopAsync();
            server.Dispose();
            sessionManager.Dispose();
        }
    }

    [Fact]
    public async Task TcpMode_RepeatedConnectDisconnect_LeavesNoSessions()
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

            for (var cycle = 0; cycle < 3; cycle++)
            {
                await client.ConnectAsync("127.0.0.1", port);
                await WaitForStateAsync(client, ConnectionState.Streaming, TimeSpan.FromSeconds(10));

                // The legacy TCP path must never bind a media plane.
                Assert.Null(client.MediaLocalPort);

                await client.DisconnectAsync($"cycle {cycle}");
                Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);
                await WaitForActiveSessionsAsync(sessionManager, 0);
            }
        }
        finally
        {
            client.Dispose();
            await server.StopAsync();
            server.Dispose();
            sessionManager.Dispose();
        }
    }

    private static async Task WaitForStateAsync(StreamClient client, ConnectionState expected, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (client.ConnectionState == expected)
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException(
            $"Client did not reach {expected} within {timeout.TotalSeconds:N0}s (current: {client.ConnectionState})");
    }

    private static async Task WaitForActiveSessionsAsync(SessionManager sessionManager, int expected)
    {
        for (var i = 0; i < 120; i++)
        {
            if (sessionManager.ActiveSessionCount == expected)
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException(
            $"Expected {expected} active session(s), found {sessionManager.ActiveSessionCount}");
    }

    private static async Task WaitForUdpPortReleasedAsync(int port)
    {
        for (var i = 0; i < 120; i++)
        {
            if (!IsUdpPortBound(port))
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"UDP port {port} was not released");
    }

    private static bool IsUdpPortBound(int port)
    {
        return IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveUdpListeners()
            .Any(endpoint => endpoint.Port == port);
    }
}
