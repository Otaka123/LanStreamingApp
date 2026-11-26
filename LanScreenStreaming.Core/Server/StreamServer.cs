using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using LanScreenStreaming.Core.Diagnostics;
using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Session;
using LanScreenStreaming.Core.Protocol;
using LanScreenStreaming.Core.Security;

namespace LanScreenStreaming.Core.Server;

/// <summary>
/// TCP server for broadcasting screen streaming to multiple clients.
/// Implements Requirements 6.1-6.5, 7.1
/// </summary>
public class StreamServer : IDisposable
{
    private readonly ILogger<StreamServer> _logger;
    private readonly SessionManager _sessionManager;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private bool _isRunning;
    private IPAddress? _bindAddress;
    private int _port;
    private string _pin = string.Empty;
    private int _streamWidth = 1280;
    private int _streamHeight = 720;
    private int _streamFramerate = 30;
    private long _streamBitrate = 5_000_000;
    private readonly KeyframeRequestGate _keyframeGate = new();

    /// <summary>
    /// Maximum time to wait for a viewer's MediaReady announcement during a
    /// negotiated RTP handshake.
    /// </summary>
    private static readonly TimeSpan MediaReadyTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Maximum time for the whole handshake (Hello → optional auth → StreamConfig
    /// → MediaReady). A client that connects and stalls cannot hold a session slot
    /// or a socket forever (audit C3).
    /// </summary>
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets whether the server is currently running.
    /// </summary>
    public bool IsRunning => _isRunning;

    /// <summary>
    /// Gets the local endpoint the server is listening on.
    /// </summary>
    public IPEndPoint? LocalEndPoint => _listener?.LocalEndpoint as IPEndPoint;

    /// <summary>
    /// Event raised when a client connects.
    /// </summary>
    public event EventHandler<ClientConnectedEventArgs>? ClientConnected;

    /// <summary>
    /// Event raised when a client disconnects.
    /// </summary>
    public event EventHandler<ClientDisconnectedEventArgs>? ClientDisconnected;

    /// <summary>
    /// Event raised when a client completes the handshake and is ready to
    /// receive the video stream.
    /// </summary>
    public event EventHandler<ClientConnectedEventArgs>? ClientStreaming;

    /// <summary>
    /// Event raised when a viewer's media sender requires a fresh keyframe (for
    /// example after the RTP sender dropped an access unit for a slow viewer).
    /// </summary>
    public event EventHandler<ClientConnectedEventArgs>? KeyframeRequired;

    /// <summary>
    /// Initializes a new instance of StreamServer.
    /// </summary>
    /// <param name="sessionManager">Session manager for client management</param>
    /// <param name="logger">Logger instance</param>
    /// <param name="metrics">Optional metrics store shared with the media senders.</param>
    public StreamServer(SessionManager sessionManager, ILogger<StreamServer> logger, StreamingMetrics? metrics = null)
    {
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Metrics = metrics;
        
        // Subscribe to session manager events
        _sessionManager.SessionAdded += OnSessionAdded;
        _sessionManager.SessionRemoved += OnSessionRemoved;
    }

    /// <summary>
    /// Optional metrics store shared with the media senders (Section 4.10).
    /// </summary>
    public StreamingMetrics? Metrics { get; }

    /// <summary>
    /// Self-signed certificate used to upgrade the control/TCP plane to TLS.
    /// When null the server accepts plaintext connections only (used by tests).
    /// Clients that begin with a TLS ClientHello are upgraded automatically;
    /// legacy plaintext clients are still accepted (audit D2).
    /// </summary>
    public X509Certificate2? TlsCertificate { get; set; }

    /// <summary>
    /// Starts the server on the specified IP address and port.
    /// Implements Requirements 6.1-6.5
    /// </summary>
    /// <param name="bindAddress">IP address to bind to</param>
    /// <param name="port">Port to listen on</param>
    /// <param name="pin">PIN for authentication (optional)</param>
    /// <param name="width">Stream width in pixels</param>
    /// <param name="height">Stream height in pixels</param>
    /// <param name="framerate">Stream framerate in fps</param>
    /// <param name="bitrate">Stream bitrate in bps</param>
    /// <param name="transport">Media transport to use for video distribution</param>
    public async Task StartAsync(IPAddress bindAddress, int port, string pin = "",
        int width = 1280, int height = 720, int framerate = 30, long bitrate = 5_000_000,
        TransportMode transport = TransportMode.Rtp, int maxClients = 5)
    {
        if (_isRunning)
            throw new InvalidOperationException("Server is already running");

        _bindAddress = bindAddress ?? throw new ArgumentNullException(nameof(bindAddress));
        _port = port;
        _pin = pin ?? string.Empty;
        _streamWidth = width;
        _streamHeight = height;
        _streamFramerate = framerate;
        _streamBitrate = bitrate;

        // Route video through the configured transport (one seam, two backends).
        _sessionManager.TransportMode = transport;
        _sessionManager.MaxClients = Math.Clamp(maxClients, 1, 20);

        _logger.LogInformation("Starting StreamServer on {Address}:{Port}", bindAddress, port);

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(bindAddress, port);
        _listener.Start(Math.Max(5, _sessionManager.MaxClients));

        _isRunning = true;

        // Start accepting clients
        _acceptTask = AcceptClientsAsync(_cts.Token);

        _logger.LogInformation("StreamServer started successfully on {LocalEndPoint}", LocalEndPoint);
    }

    /// <summary>
    /// Background task that accepts incoming client connections.
    /// </summary>
    private async Task AcceptClientsAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("AcceptClientsAsync started");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var tcpClient = await _listener!.AcceptTcpClientAsync(cancellationToken);
                    _logger.LogInformation("Client connection accepted from {RemoteEndPoint}", tcpClient.Client.RemoteEndPoint);

                    // Handle the session in a separate task
                    _ = Task.Run(() => HandleSessionAsync(tcpClient, cancellationToken), cancellationToken);
                }
                catch (ObjectDisposedException)
                {
                    // Listener was disposed, expected during shutdown
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Cancellation requested
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error accepting client connection");
                }
            }
        }
        finally
        {
            _logger.LogDebug("AcceptClientsAsync ended");
        }
    }

    /// <summary>
    /// Handles a client session after connection is accepted.
    /// </summary>
    private async Task HandleSessionAsync(TcpClient tcpClient, CancellationToken cancellationToken)
    {
        ClientSession? session = null;

        try
        {
            // Upgrade to TLS when the client opens with a TLS ClientHello and a
            // certificate is configured; plaintext clients pass through unchanged.
            Stream? tlsStream = null;
            try
            {
                tlsStream = await TryUpgradeToTlsAsync(tcpClient, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TLS handshake failed for client {RemoteEndPoint}",
                    tcpClient.Client.RemoteEndPoint);
                tcpClient.Close();
                return;
            }

            // Create session through session manager (includes blocking and rate limiting checks)
            session = await _sessionManager.CreateSessionAsync(tcpClient, tlsStream);
            
            // Set initial state
            session.SetState(ConnectionState.Handshaking, "Connection established");

            // Perform handshake and authentication under an overall timeout so a
            // stalled or malicious client cannot pin a session slot indefinitely.
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeCts.CancelAfter(HandshakeTimeout);
            await HandleHandshakeAsync(session, handshakeCts.Token);

            // If we get here, the session is successfully authenticated
            // The session will be managed by the session manager
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Session creation failed for client {RemoteEndPoint}", tcpClient.Client.RemoteEndPoint);
            tcpClient.Close();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Handshake timed out for client {RemoteEndPoint}", tcpClient.Client.RemoteEndPoint);
            session?.Dispose();
            tcpClient.Close();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling session for client {RemoteEndPoint}", tcpClient.Client.RemoteEndPoint);
            session?.Dispose();
        }
    }

    /// <summary>
    /// Handles the handshake and authentication flow with a client.
    /// Implements Requirements 13.3-13.6, 8.2
    /// </summary>
    private async Task HandleHandshakeAsync(ClientSession session, CancellationToken cancellationToken)
    {
        try
        {
            // Wait for Hello packet from client
            var helloPacket = await session.ReceivePacketAsync(cancellationToken);
            if (helloPacket.Type != PacketType.Hello)
            {
                throw new InvalidDataException($"Expected Hello packet, got {helloPacket.Type}");
            }

            var hello = PacketSerializer.DeserializePayload<HelloPacket>(helloPacket);
            if (hello == null)
            {
                throw new InvalidDataException("Failed to deserialize Hello packet");
            }

            _logger.LogInformation("Received Hello from session {SessionId}, version {Version}, hostname {Hostname}",
                session.SessionId, hello.Version, hello.Hostname);

            // Send HelloAck
            var hostname = Dns.GetHostName();
            var helloAck = new HelloAckPacket
            {
                Version = "1.0.0",
                Hostname = hostname
            };

            await session.SendPacketAsync(PacketType.HelloAck, helloAck, cancellationToken);
            _logger.LogDebug("Sent HelloAck to session {SessionId}", session.SessionId);

            // Check if PIN authentication is required
            if (!string.IsNullOrEmpty(_pin))
            {
                session.SetState(ConnectionState.Authenticating, "PIN authentication required");

                // Send AuthRequest
                var authRequest = new AuthRequestPacket
                {
                    PinRequired = true
                };

                await session.SendPacketAsync(PacketType.AuthRequest, authRequest, cancellationToken);
                _logger.LogDebug("Sent AuthRequest to session {SessionId}", session.SessionId);

                // Wait for AuthResponse
                var authResponsePacket = await session.ReceivePacketAsync(cancellationToken);
                if (authResponsePacket.Type != PacketType.AuthResponse)
                {
                    throw new InvalidDataException($"Expected AuthResponse packet, got {authResponsePacket.Type}");
                }

                var authResponse = PacketSerializer.DeserializePayload<AuthResponsePacket>(authResponsePacket);
                if (authResponse == null)
                {
                    throw new InvalidDataException("Failed to deserialize AuthResponse packet");
                }

                // Validate PIN
                if (authResponse.Pin != _pin)
                {
                    _logger.LogWarning("Authentication failed for session {SessionId} from {RemoteEndPoint}: Invalid PIN",
                        session.SessionId, session.RemoteEndPoint);

                    var authFailure = new AuthFailurePacket
                    {
                        Reason = "Invalid PIN"
                    };

                    await session.SendPacketAsync(PacketType.AuthFailure, authFailure, cancellationToken);
                    await session.DisconnectAsync("Authentication failed: Invalid PIN");
                    return;
                }

                _logger.LogInformation("Authentication successful for session {SessionId}", session.SessionId);

                // Send AuthSuccess
                var authSuccess = new AuthSuccessPacket
                {
                    SessionId = session.SessionId
                };

                await session.SendPacketAsync(PacketType.AuthSuccess, authSuccess, cancellationToken);
            }

            // Send StreamConfig (extended with media parameters when a separate
            // media plane has been negotiated, migration design §9.4).
            var useRtp = _sessionManager.TransportMode == TransportMode.Rtp;
            var streamConfig = new StreamConfigPacket
            {
                Width = _streamWidth,
                Height = _streamHeight,
                Framerate = _streamFramerate,
                Bitrate = _streamBitrate,
                Codec = "H.264"
            };

            if (useRtp)
            {
                session.MediaSsrc = GenerateSsrc();
                streamConfig.Transport = TransportMode.Rtp;
                streamConfig.PayloadType = Rtp.DefaultPayloadType;
                streamConfig.Ssrc = session.MediaSsrc;
                streamConfig.PacketizationMode = 1; // RFC 6184 non-interleaved
            }

            await session.SendPacketAsync(PacketType.StreamConfig, streamConfig, cancellationToken);
            _logger.LogInformation("Sent StreamConfig to session {SessionId} (transport {Transport})",
                session.SessionId, useRtp ? "Rtp" : "Tcp");

            if (useRtp)
            {
                // The session may only start streaming once the viewer has
                // announced the UDP endpoint it will receive RTP on.
                await AwaitMediaReadyAsync(session, cancellationToken);
            }

            // Transition to Streaming state
            session.SetState(ConnectionState.Streaming, "Handshake and authentication completed");
            _logger.LogInformation("Session {SessionId} ready for streaming", session.SessionId);

            // Let listeners (e.g. the broadcaster) know a client can now receive
            // frames, so an immediate keyframe can be produced for it.
            ClientStreaming?.Invoke(this, new ClientConnectedEventArgs
            {
                SessionId = session.SessionId,
                RemoteEndPoint = session.RemoteEndPoint
            });

            // Start the control loop for both transports so a vanished viewer (or a
            // graceful Bye) is detected from the control plane instead of only when a
            // frame write happens to fail. On the RTP path the same loop carries the
            // viewer's keyframe requests.
            if (useRtp)
            {
                session.KeyframeRequested += () => NotifyKeyframeRequired(session);
            }

            session.StartControlLoop();

            // Start heartbeat monitor handshake completes
            session.StartHeartbeatMonitor();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Handshake failed for session {SessionId}", session.SessionId);
            await session.DisconnectAsync($"Handshake failed: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Waits for the viewer's <see cref="PacketType.MediaReady"/> control message
    /// and records the advertised UDP media endpoint on the session. Bounded by a
    /// timeout so a viewer that negotiated RTP but never announces its endpoint
    /// cannot leave the session stuck in the handshake.
    /// </summary>
    private async Task AwaitMediaReadyAsync(ClientSession session, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(MediaReadyTimeout);

        Packet packet;
        try
        {
            packet = await session.ReceivePacketAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidDataException($"Timed out waiting for MediaReady from session {session.SessionId}");
        }

        if (packet.Type != PacketType.MediaReady)
        {
            throw new InvalidDataException($"Expected MediaReady packet, got {packet.Type}");
        }

        var mediaReady = PacketSerializer.DeserializePayload<MediaReadyPacket>(packet);
        if (mediaReady is null || mediaReady.ViewerUdpPort <= 0 || mediaReady.ViewerUdpPort > 65535)
        {
            throw new InvalidDataException("Invalid MediaReady packet: missing or out-of-range viewer UDP port");
        }

        session.ViewerUdpPort = mediaReady.ViewerUdpPort;
        _logger.LogInformation("Session {SessionId} media endpoint ready: viewer UDP port {Port}",
            session.SessionId, mediaReady.ViewerUdpPort);

        // Switch this viewer's media path to RTP over UDP for the rest of the
        // session. The sender owns its own socket and bounded queue, so a slow
        // viewer cannot stall the producer or the other viewers.
        var viewerIp = ((IPEndPoint)session.RemoteEndPoint).Address;
        var sender = new RtpMediaSender(viewerIp, mediaReady.ViewerUdpPort, session.MediaSsrc, _logger, metrics: Metrics);
        sender.KeyframeRequired += () => NotifyKeyframeRequired(session);
        session.SetMediaSender(sender);
    }

    /// <summary>
    /// Peeks at the first byte of the connection: a TLS ClientHello starts with
    /// 0x16 (handshake record). Only then is the stream wrapped in
    /// <see cref="SslStream"/>; anything else is treated as the legacy plaintext
    /// protocol so existing clients and tests keep working.
    /// </summary>
    private async Task<Stream?> TryUpgradeToTlsAsync(TcpClient tcpClient, CancellationToken cancellationToken)
    {
        if (TlsCertificate is null)
        {
            return null;
        }

        var socket = tcpClient.Client;
        var probe = new byte[1];
        var received = socket.Receive(probe, SocketFlags.Peek);
        if (received != 1 || probe[0] != 0x16)
        {
            return null;
        }

        var sslStream = new SslStream(tcpClient.GetStream(), leaveInnerStreamOpen: false);
        await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = TlsCertificate,
            ClientCertificateRequired = false,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, cancellationToken);

        _logger.LogInformation("TLS session established for {RemoteEndPoint} ({CipherSuite})",
            tcpClient.Client.RemoteEndPoint, sslStream.NegotiatedCipherSuite);
        return sslStream;
    }

    /// <summary>
    /// Generates a non-zero, per-session RTP synchronization source identifier.
    /// Uses a CSPRNG: the SSRC is the only "secret" keeping RTP media unspoofed
    /// on the LAN, so it must not be predictable (audit D3).
    /// </summary>
    private static uint GenerateSsrc()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        var value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return value == 0 ? 1u : value;
    }

    /// <summary>
    /// Forwards a loss-recovery keyframe request, collapsing bursts from several
    /// viewers into one IDR so a weak presenter is not asked to restart the GOP
    /// five times in the same instant.
    /// </summary>
    private void NotifyKeyframeRequired(ClientSession session)
    {
        if (!_keyframeGate.TryAcquire())
        {
            return;
        }

        KeyframeRequired?.Invoke(this, new ClientConnectedEventArgs
        {
            SessionId = session.SessionId,
            RemoteEndPoint = session.RemoteEndPoint
        });
    }

    /// <summary>
    /// Broadcasts an encoded access unit to all connected clients through the
    /// negotiated media transport.
    /// Implements Requirements 28.4-28.5
    /// </summary>
    /// <param name="accessUnit">Encoded access unit to broadcast</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task BroadcastFrameAsync(EncodedFrame accessUnit, CancellationToken cancellationToken = default)
    {
        if (!_isRunning)
        {
            _logger.LogWarning("Cannot broadcast frame: server is not running");
            return;
        }

        await _sessionManager.BroadcastToAllAsync(accessUnit, cancellationToken);
    }

    /// <summary>
    /// Stops the server and disconnects all clients.
    /// Implements Requirements 24.3
    /// </summary>
    public async Task StopAsync()
    {
        if (!_isRunning)
            return;

        _logger.LogInformation("Stopping StreamServer");

        _isRunning = false;

        // Cancel accept task
        _cts?.Cancel();

        // Stop listener
        _listener?.Stop();

        // Wait for accept task to complete
        try
        {
            _acceptTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Task may have been cancelled
        }

        // Disconnect all sessions
        await _sessionManager.DisconnectAllAsync("Server shutdown");

        _logger.LogInformation("StreamServer stopped");
    }

    /// <summary>
    /// Handles session added event.
    /// </summary>
    private void OnSessionAdded(object? sender, SessionEventArgs e)
    {
        var session = _sessionManager.GetSession(e.SessionId);
        if (session != null)
        {
            ClientConnected?.Invoke(this, new ClientConnectedEventArgs
            {
                SessionId = session.SessionId,
                RemoteEndPoint = session.RemoteEndPoint
            });
        }
    }

    /// <summary>
    /// Handles session removed event.
    /// </summary>
    private void OnSessionRemoved(object? sender, SessionEventArgs e)
    {
        ClientDisconnected?.Invoke(this, new ClientDisconnectedEventArgs
        {
            SessionId = e.SessionId
        });
    }

    /// <summary>
    /// Disposes the server and releases resources.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the server.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing) return;

        // Stop server if running
        if (_isRunning)
        {
            StopAsync().Wait(TimeSpan.FromSeconds(2));
        }

        // Unsubscribe from events
        _sessionManager.SessionAdded -= OnSessionAdded;
        _sessionManager.SessionRemoved -= OnSessionRemoved;

        // Dispose cancellation token source
        _cts?.Dispose();

        // Dispose listener
        _listener?.Stop();
    }
}

/// <summary>
/// Event arguments for client connected event.
/// </summary>
public class ClientConnectedEventArgs : EventArgs
{
    /// <summary>
    /// Session ID of the connected client.
    /// </summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>
    /// Remote endpoint of the connected client.
    /// </summary>
    public EndPoint RemoteEndPoint { get; set; } = null!;
}

/// <summary>
/// Event arguments for client disconnected event.
/// </summary>
public class ClientDisconnectedEventArgs : EventArgs
{
    /// <summary>
    /// Session ID of the disconnected client.
    /// </summary>
    public string SessionId { get; set; } = string.Empty;
}
