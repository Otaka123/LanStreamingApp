using System.Net;
using System.Net.Sockets;
using LanScreenStreaming.Core.Client;
using LanScreenStreaming.Core.Protocol;
using LanScreenStreaming.Core.Security;
using LanScreenStreaming.Core.Server;
using LanScreenStreaming.Core.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LanScreenStreaming.Tests;

/// <summary>
/// TLS + Trust-On-First-Use coverage for the control plane (audit D2):
/// encrypted handshake, fingerprint pinning, MITM rejection, and the
/// plaintext fallback for legacy clients.
/// </summary>
public class TlsSecurityTests
{
    private sealed class MemoryTrustStore : ITlsTrustStore
    {
        private readonly Dictionary<string, string> _entries = new();

        public string? GetTrustedFingerprint(string endpointKey) =>
            _entries.TryGetValue(endpointKey, out var fp) ? fp : null;

        public void TrustFingerprint(string endpointKey, string fingerprint) =>
            _entries[endpointKey] = fingerprint;
    }

    [Fact]
    public async Task Tls_Handshake_Succeeds_AndTrustStoreRecordsFingerprint()
    {
        var sessionManager = new SessionManager(NullLogger<SessionManager>.Instance, NullLoggerFactory.Instance);
        var server = new StreamServer(sessionManager, NullLogger<StreamServer>.Instance)
        {
            TlsCertificate = TestCertificates.Create()
        };
        var trustStore = new MemoryTrustStore();
        var client = new StreamClient(NullLogger<StreamClient>.Instance) { TlsTrustStore = trustStore };

        try
        {
            await server.StartAsync(IPAddress.Loopback, 0, string.Empty, 640, 360, 30, 2_000_000);
            var port = ((IPEndPoint)server.LocalEndPoint!).Port;

            await client.ConnectAsync("127.0.0.1", port);

            Assert.True(client.IsConnected);
            var trusted = trustStore.GetTrustedFingerprint($"127.0.0.1:{port}");
            Assert.False(string.IsNullOrEmpty(trusted));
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
    public async Task Tls_FingerprintChange_IsRejected()
    {
        var sessionManager = new SessionManager(NullLogger<SessionManager>.Instance, NullLoggerFactory.Instance);
        var trustStore = new MemoryTrustStore();
        var client = new StreamClient(NullLogger<StreamClient>.Instance) { TlsTrustStore = trustStore };

        // Bind a fixed port so the second server presents a different certificate
        // for the same endpoint key.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        StreamServer? server = null;
        try
        {
            server = new StreamServer(sessionManager, NullLogger<StreamServer>.Instance)
            {
                TlsCertificate = TestCertificates.Create()
            };
            await server.StartAsync(IPAddress.Loopback, port, string.Empty, 640, 360, 30, 2_000_000);

            await client.ConnectAsync("127.0.0.1", port);
            Assert.True(client.IsConnected);
            await client.DisconnectAsync("first connection");

            // Same endpoint, different certificate: TOFU must reject it.
            await server.StopAsync();
            server.Dispose();
            server = null;

            server = new StreamServer(sessionManager, NullLogger<StreamServer>.Instance)
            {
                TlsCertificate = TestCertificates.Create()
            };
            await server.StartAsync(IPAddress.Loopback, port, string.Empty, 640, 360, 30, 2_000_000);

            await Assert.ThrowsAnyAsync<Exception>(() => client.ConnectAsync("127.0.0.1", port));
            Assert.False(client.IsConnected);
        }
        finally
        {
            client.Dispose();
            if (server is not null)
            {
                await server.StopAsync();
                server.Dispose();
            }
            sessionManager.Dispose();
        }
    }

    [Fact]
    public async Task PlaintextClient_StillAccepted_WhenCertificateConfigured()
    {
        var sessionManager = new SessionManager(NullLogger<SessionManager>.Instance, NullLoggerFactory.Instance);
        var server = new StreamServer(sessionManager, NullLogger<StreamServer>.Instance)
        {
            TlsCertificate = TestCertificates.Create()
        };

        TcpClient? raw = null;
        try
        {
            await server.StartAsync(IPAddress.Loopback, 0, string.Empty, 640, 360, 30, 2_000_000);
            var port = ((IPEndPoint)server.LocalEndPoint!).Port;

            raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, port);
            var stream = raw.GetStream();

            // A legacy plaintext client sends a Hello packet directly; the first
            // byte (0x53, 'S' of the magic) is not a TLS record, so the server
            // must keep the connection on the plaintext path.
            var hello = new HelloPacket { Version = "1.0.0", Hostname = "legacy" };
            var helloBytes = PacketSerializer.Serialize(PacketType.Hello, hello);
            await stream.WriteAsync(helloBytes);
            await stream.FlushAsync();

            var reply = await PacketSerializer.DeserializeAsync(stream);
            Assert.Equal(PacketType.HelloAck, reply.Type);
        }
        finally
        {
            raw?.Dispose();
            await server.StopAsync();
            server.Dispose();
            sessionManager.Dispose();
        }
    }
}
