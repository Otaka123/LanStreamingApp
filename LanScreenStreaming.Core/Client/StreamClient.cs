using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using LanScreenStreaming.Core.Diagnostics;
using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Protocol;
using LanScreenStreaming.Core.Security;

namespace LanScreenStreaming.Core.Client;

/// <summary>
/// TCP client for receiving screen streaming from a broadcaster.
/// Implements Requirements 11.1-11.3, 11.5
/// </summary>
public class StreamClient : IDisposable
{
    private readonly ILogger<StreamClient> _logger;
    private readonly StreamingMetrics? _metrics;
    private readonly SemaphoreSlim _controlWriteLock = new(1, 1);
    private TcpClient? _tcpClient;
    private Stream? _networkStream;
    private UdpClient? _mediaClient;
    private RtpMediaReceiver? _mediaReceiver;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _reconnectTask;
    private ConnectionStateMachine _stateMachine;
    private long _bytesReceived;
    private DateTime _lastPingTimestamp;
    private string cachedHost = string.Empty;
    private int cachedPort;
    private string cachedPin = string.Empty;
    private int _reconnectBackoffSeconds = 1;
    private IDisposable? _externalCancellationRegistration;
    private bool _disposed;
    private readonly KeyframeRequestGate _keyframeGate = new();
    private readonly PacketSerializer.PacketSequence _packetSequence = new();

    /// <summary>
    /// Gets whether the client is currently connected.
    /// </summary>
    public bool IsConnected => _stateMachine.CurrentState == ConnectionState.Streaming || 
                               _stateMachine.CurrentState == ConnectionState.Degraded;

    /// <summary>
    /// Gets the current connection state.
    /// </summary>
    public ConnectionState ConnectionState => _stateMachine.CurrentState;

    /// <summary>
    /// Gets the remote endpoint of the broadcaster.
    /// </summary>
    public EndPoint? RemoteEndPoint { get; private set; }

    /// <summary>
    /// Gets the total bytes received.
    /// </summary>
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    /// <summary>
    /// Gets the current reconnection backoff in seconds.
    /// </summary>
    public int ReconnectBackoffSeconds => _reconnectBackoffSeconds;

    /// <summary>
    /// Event raised when an encoded access unit is received, from either the TCP
    /// or the RTP media path.
    /// </summary>
    public event EventHandler<VideoFrameReceivedEventArgs>? FrameReceived;

    /// <summary>
    /// Event raised when the connection state changes.
    /// </summary>
    public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;

    /// <summary>
    /// Event raised when the stream configuration is received from the broadcaster.
    /// Allows early initialization of the video decoder and display target.
    /// </summary>
    public event EventHandler<StreamConfigPacket>? StreamConfigReceived;

    /// <summary>
    /// Event raised when the client disconnects.
    /// </summary>
    public event EventHandler<DisconnectedEventArgs>? Disconnected;

    /// <summary>
    /// Stream configuration received from broadcaster.
    /// </summary>
    public StreamConfigPacket? StreamConfig { get; private set; }

    /// <summary>
    /// Local UDP port bound for receiving RTP media, or null when the legacy TCP
    /// media path is in use.
    /// </summary>
    public int? MediaLocalPort { get; private set; }

    /// <summary>
    /// Optional Trust-On-First-Use store for broadcaster certificates. When set,
    /// the first connection to an endpoint records its certificate fingerprint
    /// and later connections are rejected if the fingerprint changes (audit D2).
    /// When null, any certificate is accepted (tests and legacy tooling).
    /// </summary>
    public ITlsTrustStore? TlsTrustStore { get; set; }

    /// <summary>
    /// The UDP socket bound for media reception, or null on the legacy TCP path.
    /// The media receiver (later phase) reads from this socket.
    /// </summary>
    internal UdpClient? MediaClient => _mediaClient;

    /// <summary>
    /// Initializes a new instance of StreamClient.
    /// </summary>
    /// <param name="logger">Logger instance</param>
    /// <param name="metrics">Optional metrics store for diagnostics.</param>
    public StreamClient(ILogger<StreamClient> logger, StreamingMetrics? metrics = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _metrics = metrics;
        _stateMachine = new ConnectionStateMachine();
        _stateMachine.StateChanged += OnStateChanged;
    }

    /// <summary>
    /// RTP reassembly statistics for the active media receiver, or null on the TCP
    /// path. Diagnostics only (Section 4.10).
    /// </summary>
    public RtpReceiverStatistics? MediaStatistics => _mediaReceiver?.Statistics;

    /// <summary>
    /// Number of packets currently held in the media receiver's reorder buffer.
    /// Diagnostics only (Section 4.10).
    /// </summary>
    public int MediaBufferedPackets => _mediaReceiver?.BufferedPacketCount ?? 0;

    /// <summary>
    /// Connects to a broadcaster.
    /// Implements Requirements 11.1-11.3, 11.5
    /// </summary>
    /// <param name="host">Broadcaster host IP or hostname</param>
    /// <param name="port">Broadcaster port</param>
    /// <param name="pin">PIN for authentication (if required)</param>
    /// <param name="cancellationToken">Optional external cancellation token</param>
    public async Task ConnectAsync(string host, int port, string pin = "", CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Host cannot be empty", nameof(host));

        if (port < 1 || port > 65535)
            throw new ArgumentException("Invalid port number", nameof(port));

        // Cache connection parameters for reconnection
        cachedHost = host;
        cachedPort = port;
        cachedPin = pin ?? string.Empty;

        _logger.LogInformation("Connecting to broadcaster at {Host}:{Port}", host, port);

        _externalCancellationRegistration?.Dispose();
        _externalCancellationRegistration = null;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        if (cancellationToken.CanBeCanceled)
        {
            _externalCancellationRegistration = cancellationToken.Register(() =>
            {
                try { _cts?.Cancel(); }
                catch (ObjectDisposedException) { }
            });
        }
        _stateMachine.TransitionTo(ConnectionState.Connecting, "Initiating connection");

        try
        {
            _tcpClient = new TcpClient();
            await _tcpClient.ConnectAsync(host, port);

            // Upgrade the control/TCP plane to TLS. The server detects the
            // ClientHello and wraps its side automatically; plaintext servers
            // (tests, legacy builds) fail the handshake and are reported as
            // connection errors.
            var sslStream = new SslStream(_tcpClient.GetStream(), leaveInnerStreamOpen: false);
            await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    ValidateServerCertificate(host, port, certificate)
            }, _cts.Token);

            _networkStream = sslStream;
            RemoteEndPoint = _tcpClient.Client.RemoteEndPoint;

            _logger.LogInformation("Connected to broadcaster at {RemoteEndPoint}", RemoteEndPoint);

            // Perform handshake
            await PerformHandshakeAsync(cachedPin, _cts.Token);

            // Start receive loop
            _receiveTask = ReceivePacketsAsync(_cts.Token);

            _stateMachine.TransitionTo(ConnectionState.Streaming, "Connection established and streaming started");
            _logger.LogInformation("StreamClient connected successfully, state: {State}", ConnectionState);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to broadcaster");
            _stateMachine.TransitionTo(ConnectionState.Error, $"Connection failed: {ex.Message}");
            
            // Clean up on connection failure
            Cleanup();
            
            throw;
        }
    }

    /// <summary>
    /// Trust-On-First-Use validation of the broadcaster certificate: the first
    /// connection to an endpoint records its SHA-256 fingerprint; later
    /// connections are accepted only when the fingerprint matches (audit D2).
    /// </summary>
    private bool ValidateServerCertificate(string host, int port, X509Certificate? certificate)
    {
        var store = TlsTrustStore;
        if (store is null)
        {
            return true; // No trust store configured: accept (tests/legacy tooling).
        }

        if (certificate is null)
        {
            _logger.LogWarning("Broadcaster at {Host}:{Port} presented no certificate", host, port);
            return false;
        }

        var endpointKey = $"{host}:{port}";
        var fingerprint = SelfSignedCertificateProvider.Fingerprint(
            X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()));
        var trusted = store.GetTrustedFingerprint(endpointKey);

        if (trusted is null)
        {
            store.TrustFingerprint(endpointKey, fingerprint);
            _logger.LogInformation(
                "Trusted new broadcaster certificate for {Endpoint} (fingerprint {Fingerprint})",
                endpointKey, fingerprint);
            return true;
        }

        if (!string.Equals(trusted, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Broadcaster certificate fingerprint changed for {Endpoint}: expected {Expected}, got {Actual}. " +
                "Possible man-in-the-middle attack; connection rejected.",
                endpointKey, trusted, fingerprint);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Performs the handshake with the broadcaster.
    /// Implements Requirements 13.4-13.5
    /// </summary>
    private async Task PerformHandshakeAsync(string pin, CancellationToken cancellationToken)
    {
        _stateMachine.TransitionTo(ConnectionState.Handshaking, "Starting handshake");

        // Send Hello packet
        var hostname = Dns.GetHostName();
        var helloPacket = new HelloPacket
        {
            Version = "1.0.0",
            Hostname = hostname,
            MaxWidth = 1920,
            MaxHeight = 1080
        };

        var helloBytes = PacketSerializer.Serialize(PacketType.Hello, helloPacket, _packetSequence);
        await WriteControlAsync(helloBytes, cancellationToken);

        _logger.LogDebug("Sent Hello packet to broadcaster");

        // Receive HelloAck
        var helloAckPacket = await PacketSerializer.DeserializeAsync(_networkStream!, cancellationToken);
        if (helloAckPacket.Type != PacketType.HelloAck)
        {
            throw new InvalidDataException($"Expected HelloAck packet, got {helloAckPacket.Type}");
        }

        var helloAck = PacketSerializer.DeserializePayload<HelloAckPacket>(helloAckPacket);
        if (helloAck == null)
        {
            throw new InvalidDataException("Failed to deserialize HelloAck packet");
        }

        _logger.LogInformation("Received HelloAck from broadcaster, version {Version}, hostname {Hostname}",
            helloAck.Version, helloAck.Hostname);

        // Check for AuthRequest
        var authRequestPacket = await PacketSerializer.DeserializeAsync(_networkStream!, cancellationToken);
        if (authRequestPacket.Type == PacketType.AuthRequest)
        {
            _stateMachine.TransitionTo(ConnectionState.Authenticating, "Authentication required");

            var authRequest = PacketSerializer.DeserializePayload<AuthRequestPacket>(authRequestPacket);
            if (authRequest == null || !authRequest.PinRequired)
            {
                throw new InvalidDataException("Invalid AuthRequest packet");
            }

            _logger.LogDebug("Received AuthRequest, PIN required");

            // Send AuthResponse with PIN
            var authResponse = new AuthResponsePacket
            {
                Pin = pin
            };

            var authResponseBytes = PacketSerializer.Serialize(PacketType.AuthResponse, authResponse, _packetSequence);
            await WriteControlAsync(authResponseBytes, cancellationToken);

            _logger.LogDebug("Sent AuthResponse with PIN");

            // Receive AuthSuccess or AuthFailure
            var authResultPacket = await PacketSerializer.DeserializeAsync(_networkStream!, cancellationToken);
            
            if (authResultPacket.Type == PacketType.AuthFailure)
            {
                var authFailure = PacketSerializer.DeserializePayload<AuthFailurePacket>(authResultPacket);
                throw new UnauthorizedAccessException($"Authentication failed: {authFailure?.Reason ?? "Unknown reason"}");
            }

            if (authResultPacket.Type != PacketType.AuthSuccess)
            {
                throw new InvalidDataException($"Expected AuthSuccess packet, got {authResultPacket.Type}");
            }

            var authSuccess = PacketSerializer.DeserializePayload<AuthSuccessPacket>(authResultPacket);
            _logger.LogInformation("Authentication successful, session ID: {SessionId}", authSuccess?.SessionId);
        }
        else if (authRequestPacket.Type != PacketType.StreamConfig)
        {
            throw new InvalidDataException($"Expected AuthRequest or StreamConfig packet, got {authRequestPacket.Type}");
        }

        // Receive StreamConfig
        var streamConfigPacket = authRequestPacket.Type == PacketType.StreamConfig 
            ? authRequestPacket 
            : await PacketSerializer.DeserializeAsync(_networkStream!, cancellationToken);

        if (streamConfigPacket.Type != PacketType.StreamConfig)
        {
            throw new InvalidDataException($"Expected StreamConfig packet, got {streamConfigPacket.Type}");
        }

        StreamConfig = PacketSerializer.DeserializePayload<StreamConfigPacket>(streamConfigPacket);
        if (StreamConfig == null)
        {
            throw new InvalidDataException("Failed to deserialize StreamConfig packet");
        }

        _logger.LogInformation("Received StreamConfig: {Width}x{Height} @ {Framerate}fps, {Bitrate}bps, codec: {Codec}",
            StreamConfig.Width, StreamConfig.Height, StreamConfig.Framerate, StreamConfig.Bitrate, StreamConfig.Codec);

        // Notify listeners immediately so the video decoder and render target can be pre-warmed
        StreamConfigReceived?.Invoke(this, StreamConfig);

        // When the server negotiated a separate media plane, bind a local UDP
        // socket and announce the viewer's endpoint so the server can send RTP.
        if (StreamConfig.Transport == TransportMode.Rtp)
        {
            _mediaClient = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            UdpLan.Configure(_mediaClient);
            MediaLocalPort = ((IPEndPoint)_mediaClient.Client.LocalEndPoint!).Port;

            var mediaReady = new MediaReadyPacket { ViewerUdpPort = MediaLocalPort.Value };
            var mediaReadyBytes = PacketSerializer.Serialize(PacketType.MediaReady, mediaReady, _packetSequence);
            await WriteControlAsync(mediaReadyBytes, cancellationToken);

            _logger.LogInformation("Negotiated {Transport} media; announced viewer UDP port {Port}",
                StreamConfig.Transport, MediaLocalPort);

            // Join the media plane: read RTP from the bound socket, reassemble AUs
            // and surface them through the same FrameReceived event as the TCP path.
            _mediaReceiver = new RtpMediaReceiver(_mediaClient, _logger, StreamConfig.Ssrc, metrics: _metrics);
            _mediaReceiver.AccessUnitReceived += OnMediaAccessUnit;
            _mediaReceiver.KeyframeRequested += OnMediaKeyframeRequested;
            await _mediaReceiver.StartAsync(cancellationToken);

            // Ask for an immediate IDR so playback starts without waiting for the
            // encoder's next periodic keyframe. This also covers a reconnect, where
            // the receiver restarts with empty buffers.
            await SendKeyframeRequestAsync();
        }
    }

    /// <summary>
    /// Writes a control packet to the TCP control stream, serializing concurrent
    /// writers (the control receive loop and the media keyframe-request path).
    /// </summary>
    private async Task WriteControlAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        await _controlWriteLock.WaitAsync(cancellationToken);
        try
        {
            await _networkStream!.WriteAsync(bytes, cancellationToken);
            await _networkStream.FlushAsync(cancellationToken);
        }
        finally
        {
            _controlWriteLock.Release();
        }
    }

    /// <summary>
    /// Forwards an access unit reassembled by the RTP media receiver.
    /// </summary>
    private void OnMediaAccessUnit(EncodedFrame accessUnit)
    {
        FrameReceived?.Invoke(this, new VideoFrameReceivedEventArgs { AccessUnit = accessUnit });
    }

    /// <summary>
    /// Asks the presenter for a fresh keyframe over the control plane after the
    /// media receiver lost data.
    /// </summary>
    private void OnMediaKeyframeRequested() => RequestKeyframeRecovery();

    /// <summary>
    /// Asks the presenter for a fresh IDR. Used after packet loss and when the
    /// viewer drops frames because it cannot keep up. Requests closer together
    /// than <see cref="KeyframeRequestGate.DefaultMinIntervalMs"/> are ignored.
    /// </summary>
    public void RequestKeyframeRecovery()
    {
        if (!_keyframeGate.TryAcquire())
        {
            return;
        }

        _ = SendKeyframeRequestAsync();
    }

    private async Task SendKeyframeRequestAsync()
    {
        var receiver = _mediaReceiver;
        if (receiver is null)
        {
            return;
        }

        try
        {
            var bytes = PacketSerializer.Serialize(
                PacketType.KeyframeRequest, new KeyframeRequestPacket { Reason = "media loss" }, _packetSequence);
            await WriteControlAsync(bytes, _cts?.Token ?? CancellationToken.None);
            _mediaReceiver?.ClearKeyframeNeeded();
        }
        catch (Exception ex) when (ex is IOException or SocketException
            or ObjectDisposedException or OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to send keyframe request to broadcaster");
        }
    }

    /// <summary>
    /// Background task that receives packets from the broadcaster.
    /// Implements Requirements 11.7-11.8, 29.3-29.4
    /// </summary>
    private async Task ReceivePacketsAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("ReceivePacketsAsync started");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var packet = await PacketSerializer.DeserializeAsync(_networkStream!, cancellationToken);

                    Interlocked.Add(ref _bytesReceived, packet.TotalSize);

                    switch (packet.Type)
                    {
                        case PacketType.VideoFrame:
                            var videoFrame = PacketSerializer.DeserializeVideoFrame(packet);
                            if (videoFrame != null)
                            {
                                // Normalize the TCP path to the same EncodedFrame shape
                                // the RTP media receiver produces, so consumers are
                                // identical across both transports.
                                FrameReceived?.Invoke(this, new VideoFrameReceivedEventArgs
                                {
                                    AccessUnit = new EncodedFrame
                                    {
                                        Data = videoFrame.Data,
                                        IsKeyframe = videoFrame.IsKeyframe,
                                        Timestamp = videoFrame.CaptureTimestamp,
                                        FrameNumber = videoFrame.FrameNumber
                                    }
                                });
                            }
                            break;

                        case PacketType.Ping:
                            var ping = PacketSerializer.DeserializePayload<PingPacket>(packet);
                            if (ping != null)
                            {
                                _lastPingTimestamp = DateTime.UtcNow;
                                
                                // Send Pong response
                                var pong = new PongPacket
                                {
                                    PingTimestamp = ping.Timestamp,
                                    Timestamp = DateTime.UtcNow.Ticks,
                                    Sequence = ping.Sequence
                                };

                                var pongBytes = PacketSerializer.Serialize(PacketType.Pong, pong, _packetSequence);
                                await WriteControlAsync(pongBytes, cancellationToken);
                            }
                            break;

                        case PacketType.Bye:
                            var bye = PacketSerializer.DeserializePayload<ByePacket>(packet);
                            _logger.LogInformation("Received Bye packet from broadcaster: {Reason}", bye?.Reason ?? "No reason");
                            await DisconnectAsync("Broadcaster disconnected");
                            return;

                        case PacketType.Stats:
                            // Statistics packet, could be used for monitoring
                            break;

                        default:
                            _logger.LogWarning("Received unexpected packet type: {PacketType}", packet.Type);
                            break;
                    }
                }
                catch (InvalidDataException ex)
                {
                    _logger.LogError(ex, "Invalid packet received");
                    await DisconnectAsync("Invalid packet received");
                    return;
                }
                catch (IOException ex)
                {
                    _logger.LogError(ex, "Network error while receiving packets");
                    HandleConnectionLoss();
                    return;
                }
                catch (SocketException ex)
                {
                    _logger.LogError(ex, "Socket error while receiving packets");
                    HandleConnectionLoss();
                    return;
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown
                    break;
                }
            }
        }
        finally
        {
            _logger.LogDebug("ReceivePacketsAsync ended");
        }
    }

    /// <summary>
    /// Background task that monitors heartbeat from broadcaster.
    /// Implements Requirements 9.4-9.5
    /// </summary>
    private async Task HeartbeatMonitorAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("HeartbeatMonitorAsync started");
        _lastPingTimestamp = DateTime.UtcNow;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);

                var timeSinceLastPing = DateTime.UtcNow - _lastPingTimestamp;

                if (timeSinceLastPing > TimeSpan.FromSeconds(60))
                {
                    _logger.LogWarning("Heartbeat timeout: no ping received for {Seconds}s", timeSinceLastPing.TotalSeconds);
                    HandleConnectionLoss();
                    return;
                }
                else if (timeSinceLastPing > TimeSpan.FromSeconds(20) && ConnectionState == ConnectionState.Streaming)
                {
                    _stateMachine.TransitionTo(ConnectionState.Degraded, "No ping received for 20 seconds");
                    _logger.LogWarning("Connection degraded: no ping received for 20 seconds");
                }
            }
        }
        finally
        {
            _logger.LogDebug("HeartbeatMonitorAsync ended");
        }
    }

    /// <summary>
    /// Handles connection loss and initiates reconnection if enabled.
    /// Implements Requirements 10.1-10.6
    /// </summary>
    private void HandleConnectionLoss()
    {
        _stateMachine.TransitionTo(ConnectionState.Error, "Connection lost");

        // A lost control connection or socket error is a transport error.
        _metrics?.RecordTransportError();

        // Release the media plane and the dead control connection before the
        // reconnect so no UDP port, socket, or receive loop leaks across attempts.
        ReleaseTransport();

        // Start auto-reconnect
        if (_reconnectTask == null || _reconnectTask.IsCompleted)
        {
            _reconnectTask = AutoReconnectAsync();
        }
    }

    /// <summary>
    /// Auto-reconnects with exponential backoff.
    /// Implements Requirements 10.1-10.6
    /// </summary>
    private async Task AutoReconnectAsync()
    {
        _logger.LogInformation("Starting auto-reconnect with exponential backoff");
        _stateMachine.TransitionTo(ConnectionState.Reconnecting, "Auto-reconnect initiated");

        while (!_cts!.IsCancellationRequested)
        {
            try
            {
                _logger.LogInformation("Reconnecting in {Seconds} seconds...", _reconnectBackoffSeconds);
                
                // Wait for backoff period
                await Task.Delay(TimeSpan.FromSeconds(_reconnectBackoffSeconds), _cts.Token);

                // Attempt reconnection
                await ConnectAsync(cachedHost, cachedPort, cachedPin);

                // If successful, reset backoff
                _reconnectBackoffSeconds = 1;
                _metrics?.RecordReconnect();
                _logger.LogInformation("Reconnection successful");
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Reconnection attempt failed");

                // Exponential backoff: double the delay, max 60 seconds
                _reconnectBackoffSeconds = Math.Min(_reconnectBackoffSeconds * 2, 60);

                // If max backoff reached, stop trying
                if (_reconnectBackoffSeconds >= 60)
                {
                    _logger.LogError("Max reconnection backoff reached, stopping auto-reconnect");
                    _stateMachine.TransitionTo(ConnectionState.Error, "Max reconnection attempts reached");
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Disconnects from the broadcaster.
    /// Implements Requirements 24.3
    /// </summary>
    public async Task DisconnectAsync(string reason = "User disconnected")
    {
        _logger.LogInformation("Disconnecting from broadcaster: {Reason}", reason);

        _stateMachine.TransitionTo(ConnectionState.Closing, reason);

        try
        {
            // Send Bye packet
            if (_networkStream != null && _tcpClient?.Connected == true)
            {
                var byePacket = new ByePacket
                {
                    Reason = reason,
                    UserInitiated = true
                };

                var byeBytes = PacketSerializer.Serialize(PacketType.Bye, byePacket, _packetSequence);
                await WriteControlAsync(byeBytes, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send Bye packet");
        }

        Cleanup();

        Disconnected?.Invoke(this, new DisconnectedEventArgs { Reason = reason });
    }

    /// <summary>
    /// Cleans up resources.
    /// </summary>
    private void Cleanup()
    {
        _cts?.Cancel();

        ReleaseTransport();

        // Wait briefly for background tasks to complete. Never wait on the current
        // task to avoid a self-wait deadlock (e.g. when called from the receive loop).
        WaitShort(_receiveTask, 1000);
        WaitShort(_reconnectTask, 1000);

        _stateMachine.TransitionTo(ConnectionState.Disconnected, "Cleanup completed");
    }

    /// <summary>
    /// Releases the media plane (RTP receiver + UDP socket) and the TCP control
    /// connection, and drops the negotiated stream configuration. Idempotent and
    /// safe to call from the receive loop. It does not change the connection
    /// state, so it is also used before a reconnect (where the state must remain
    /// free to move to <see cref="ConnectionState.Reconnecting"/>).
    /// </summary>
    private void ReleaseTransport()
    {
        // Stop the RTP media receiver before closing its socket. Disposing the
        // socket below unblocks any pending UDP receive so the loop exits promptly.
        var receiver = _mediaReceiver;
        _mediaReceiver = null;
        if (receiver is not null)
        {
            receiver.AccessUnitReceived -= OnMediaAccessUnit;
            receiver.KeyframeRequested -= OnMediaKeyframeRequested;
            _ = receiver.DisposeAsync().AsTask().ContinueWith(
                t => _logger.LogWarning(t.Exception, "Error disposing RTP media receiver"),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        // Close network resources first so blocking reads/writes unblock quickly
        // and background tasks can exit promptly.
        try { _networkStream?.Close(); } catch { }
        try { _tcpClient?.Close(); } catch { }
        try { _mediaClient?.Close(); } catch { }
        _mediaClient?.Dispose();
        _mediaClient = null;
        MediaLocalPort = null;

        // Drop the negotiation state so a reconnect negotiates a fresh media
        // endpoint (new SSRC and port) instead of reusing stale parameters.
        StreamConfig = null;
    }

    /// <summary>
    /// Waits for a task to complete with a short timeout, without blocking the
    /// currently executing task (which would cause a self-wait deadlock).
    /// </summary>
    private static void WaitShort(Task? task, int millisecondsTimeout)
    {
        if (task == null || task.IsCompleted)
        {
            return;
        }

        // Avoid self-wait deadlock when called from within the task itself.
        if (task.Id == Task.CurrentId)
        {
            return;
        }

        try
        {
            task.Wait(millisecondsTimeout);
        }
        catch (AggregateException)
        {
            // Tasks may have been cancelled or faulted during shutdown.
        }
    }

    /// <summary>
    /// Handles state changed event.
    /// </summary>
    private void OnStateChanged(object? sender, StateChangedEventArgs e)
    {
        ConnectionStateChanged?.Invoke(this, new ConnectionStateChangedEventArgs
        {
            PreviousState = e.PreviousState,
            NewState = e.NewState,
            Reason = e.Reason,
            Timestamp = e.Timestamp
        });
    }

    /// <summary>
    /// Disposes the client and releases resources.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the client.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || _disposed) return;

        _disposed = true;
        _logger.LogInformation("Disposing StreamClient");

        Cleanup();

        _externalCancellationRegistration?.Dispose();
        _cts?.Dispose();
        _stateMachine.StateChanged -= OnStateChanged;

        _logger.LogInformation("StreamClient disposed");
    }
}

/// <summary>
/// Event arguments for the access-unit received event.
/// </summary>
public class VideoFrameReceivedEventArgs : EventArgs
{
    /// <summary>
    /// Encoded access unit (Annex-B H.264) from the TCP or RTP media path.
    /// </summary>
    public EncodedFrame AccessUnit { get; set; } = null!;
}

/// <summary>
/// Event arguments for connection state changed event.
/// </summary>
public class ConnectionStateChangedEventArgs : EventArgs
{
    /// <summary>
    /// Previous connection state.
    /// </summary>
    public ConnectionState PreviousState { get; set; }

    /// <summary>
    /// New connection state.
    /// </summary>
    public ConnectionState NewState { get; set; }

    /// <summary>
    /// Reason for state change.
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// Timestamp when the state changed.
    /// </summary>
    public DateTime Timestamp { get; set; }
}

/// <summary>
/// Event arguments for disconnected event.
/// </summary>
public class DisconnectedEventArgs : EventArgs
{
    /// <summary>
    /// Reason for disconnection.
    /// </summary>
    public string Reason { get; set; } = string.Empty;
}
