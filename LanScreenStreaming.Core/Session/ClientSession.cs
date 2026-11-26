using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Protocol;

namespace LanScreenStreaming.Core.Session;

/// <summary>
/// Manages a single client connection for streaming.
/// Implements Requirements 7.3, 28.1-28.3
/// </summary>
public class ClientSession : IDisposable
{
    private readonly ILogger<ClientSession> _logger;
    private readonly TcpClient _tcpClient;
    private readonly Stream _networkStream;
    private readonly Diagnostics.StreamingMetrics? _metrics;
    private readonly Channel<byte[]> _frameChannel;
    private readonly CancellationTokenSource _cts;

    /// <summary>
    /// Serializes writes to the control stream: the frame sender and the
    /// post-handshake control loop (Bye/Ping responses) share one socket, and
    /// interleaving their bytes would corrupt both packet streams.
    /// </summary>
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConnectionStateMachine _stateMachine;
    private readonly PacketSerializer.PacketSequence _packetSequence = new();
    private Task? _sendTask;
    private Task? _heartbeatTask;
    private Task? _controlTask;
    private long _bytesSent;
    private DateTime _connectionTime;
    private bool _disposed;

    // Liveness tracking for the heartbeat monitor: updated on every control
    // packet received from the viewer (audit H2).
    private long _lastActivityUtcTicks;
    private int _pingSequence;

    /// <summary>
    /// Unique session ID (8-character GUID prefix).
    /// </summary>
    public string SessionId { get; }

    /// <summary>
    /// Remote endpoint of the client.
    /// </summary>
    public EndPoint RemoteEndPoint { get; }

    /// <summary>
    /// Current connection state.
    /// </summary>
    public ConnectionState ConnectionState => _stateMachine.CurrentState;

    /// <summary>
    /// Total bytes sent to this client.
    /// </summary>
    public long BytesSent => Interlocked.Read(ref _bytesSent);

    /// <summary>
    /// Time when the connection was established.
    /// </summary>
    public DateTime ConnectionTime => _connectionTime;

    /// <summary>
    /// Event raised when the session is disconnected.
    /// </summary>
    public event EventHandler<SessionDisconnectedEventArgs>? Disconnected;

    /// <summary>
    /// Event raised when the viewer asks for a fresh keyframe over the control
    /// plane (e.g. after the RTP media receiver lost data). The broadcaster
    /// translates this into an encoder keyframe request.
    /// </summary>
    public event Action? KeyframeRequested;

    /// <summary>
    /// Per-session packet sequence counter shared by control packets and the TCP
    /// media path, so sequence numbers are monotonic per connection.
    /// </summary>
    internal PacketSerializer.PacketSequence PacketSequence => _packetSequence;

    /// <summary>
    /// The media sender that delivers encoded access units to this viewer.
    /// Defaults to the legacy TCP path and may be replaced with the RTP sender
    /// once the transport has been negotiated.
    /// </summary>
    public IMediaSender MediaSender { get; private set; } = null!;

    /// <summary>
    /// Live send statistics for this viewer's media path (queue depth and drops
    /// for the RTP transport; empty on the TCP path). Diagnostics only.
    /// </summary>
    public MediaSenderStatistics MediaStatistics => MediaSender.Statistics;

    /// <summary>
    /// The viewer's negotiated UDP media port, learned from the MediaReady control
    /// message. Null while the legacy TCP media path is in use.
    /// </summary>
    public int? ViewerUdpPort { get; set; }

    /// <summary>
    /// The RTP synchronization source advertised to this viewer during media
    /// endpoint negotiation. Zero while the legacy TCP media path is in use.
    /// </summary>
    public uint MediaSsrc { get; set; }

    /// <summary>
    /// Initializes a new instance of ClientSession.
    /// </summary>
    /// <param name="tcpClient">TCP client for the connection</param>
    /// <param name="logger">Logger instance</param>
    /// <param name="networkStream">Optional pre-established stream (e.g. an
    /// SslStream after TLS upgrade); defaults to the TCP client's raw stream.</param>
    /// <param name="metrics">Optional metrics store for RTT sampling.</param>
    public ClientSession(TcpClient tcpClient, ILogger<ClientSession> logger, Stream? networkStream = null,
        Diagnostics.StreamingMetrics? metrics = null)
    {
        _tcpClient = tcpClient ?? throw new ArgumentNullException(nameof(tcpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _metrics = metrics;
        // Disable Nagle's algorithm: latency matters far more than packet efficiency here.
        _tcpClient.NoDelay = true;
        _networkStream = networkStream ?? tcpClient.GetStream();
        _cts = new CancellationTokenSource();
        _stateMachine = new ConnectionStateMachine();
        _connectionTime = DateTime.UtcNow;
        _lastActivityUtcTicks = DateTime.UtcNow.Ticks;

        // Generate 8-character session ID from GUID
        SessionId = Guid.NewGuid().ToString("N").Substring(0, 8);
        RemoteEndPoint = tcpClient.Client.RemoteEndPoint ?? new IPEndPoint(IPAddress.None, 0);

        // A depth-1 queue that drops the oldest frame keeps latency minimal: the
        // client always receives the freshest frame instead of a backlog of stale
        // ones. The screen-capture stage drops frames as well, so the pipeline
        // never accumulates.
        _frameChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _logger.LogInformation("ClientSession created: {SessionId} from {RemoteEndPoint}", SessionId, RemoteEndPoint);

        // Start background task to send packets
        _sendTask = SendPacketsAsync(_cts.Token);

        // Default to the legacy TCP media path; the transport may be switched to
        // RTP once media endpoint negotiation completes.
        MediaSender = new TcpMediaSender(this);

        // Note: HeartbeatMonitor disabled to fix connection instability
        // _heartbeatTask = HeartbeatMonitorAsync(_cts.Token);
    }

    /// <summary>
    /// Replaces the media sender for this session, e.g. with the RTP sender once
    /// the viewer has negotiated a UDP media endpoint. The previous sender is
    /// disposed.
    /// </summary>
    /// <param name="mediaSender">New media sender to use.</param>
    public void SetMediaSender(IMediaSender mediaSender)
    {
        ArgumentNullException.ThrowIfNull(mediaSender);

        var previous = MediaSender;
        MediaSender = mediaSender;

        if (previous is not null && !ReferenceEquals(previous, mediaSender))
        {
            _ = previous.DisposeAsync().AsTask().ContinueWith(
                t => _logger.LogWarning(t.Exception, "Error disposing replaced media sender for session {SessionId}", SessionId),
                TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    /// <summary>
    /// Enqueues an already-serialized frame packet for transmission to the client.
    /// The packet is serialized once by the server and shared by all sessions.
    /// </summary>
    /// <param name="packetBytes">Serialized video frame packet</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task EnqueueFrameAsync(byte[] packetBytes, CancellationToken cancellationToken = default)
    {
        try
        {
            await _frameChannel.Writer.WriteAsync(packetBytes, cancellationToken);
        }
        catch (ChannelClosedException)
        {
            _logger.LogWarning("Frame channel closed for session {SessionId}", SessionId);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
    }

    /// <summary>
    /// Background task that drains the frame channel and sends packets to the client.
    /// </summary>
    private async Task SendPacketsAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("SendPacketsAsync started for session {SessionId}", SessionId);

        try
        {
            await foreach (var packetBytes in _frameChannel.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await WriteToStreamAsync(packetBytes, flush: false, cancellationToken);
                    Interlocked.Add(ref _bytesSent, packetBytes.Length);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                    _logger.LogError(ex, "Error sending frame to session {SessionId}", SessionId);
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("SendPacketsAsync cancelled for session {SessionId}", SessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SendPacketsAsync failed for session {SessionId}", SessionId);
        }
        finally
        {
            _logger.LogDebug("SendPacketsAsync ended for session {SessionId}", SessionId);
        }
    }

    /// <summary>
    /// Sends a packet to the client.
    /// </summary>
    /// <typeparam name="T">Payload type</typeparam>
    /// <param name="packetType">Packet type</param>
    /// <param name="payload">Payload object</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task SendPacketAsync<T>(PacketType packetType, T payload, CancellationToken cancellationToken = default)
    {
        try
        {
            var packetBytes = PacketSerializer.Serialize(packetType, payload, _packetSequence);
            await WriteToStreamAsync(packetBytes, flush: true, cancellationToken);

            Interlocked.Add(ref _bytesSent, packetBytes.Length);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            _logger.LogError(ex, "Error sending packet to session {SessionId}", SessionId);
            throw;
        }
    }

    /// <summary>
    /// Writes bytes to the control stream under the write lock so frame and
    /// control packets never interleave on the shared socket.
    /// </summary>
    private async Task WriteToStreamAsync(ReadOnlyMemory<byte> bytes, bool flush, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _networkStream.WriteAsync(bytes, cancellationToken);
            if (flush)
            {
                await _networkStream.FlushAsync(cancellationToken);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Receives a packet from the client.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Received packet</returns>
    public async Task<Packet> ReceivePacketAsync(CancellationToken cancellationToken = default)
    {
        return await PacketSerializer.DeserializeAsync(_networkStream, cancellationToken);
    }

    /// <summary>
    /// Starts the heartbeat monitor after handshake is complete.
    /// </summary>
    public void StartHeartbeatMonitor()
    {
        if (_heartbeatTask == null || _heartbeatTask.IsCompleted)
        {
            _heartbeatTask = HeartbeatMonitorAsync(_cts.Token);
            _logger.LogDebug("HeartbeatMonitor started for session {SessionId}", SessionId);
        }
    }

    /// <summary>
    /// Starts the post-handshake control loop that reads viewer control messages
    /// (keyframe requests, pongs, bye) on the TCP connection.
    /// </summary>
    public void StartControlLoop()
    {
        if (_controlTask == null || _controlTask.IsCompleted)
        {
            _controlTask = ControlLoopAsync(_cts.Token);
            _logger.LogDebug("Control loop started for session {SessionId}", SessionId);
        }
    }

    /// <summary>
    /// Reads and handles control packets from the viewer after the handshake.
    /// </summary>
    private async Task ControlLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Packet packet;

                try
                {
                    packet = await ReceivePacketAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (InvalidDataException ex)
                {
                    _logger.LogError(ex, "Invalid control packet from session {SessionId}", SessionId);
                    await DisconnectAsync("Invalid control packet");
                    return;
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    _logger.LogInformation(ex, "Control connection closed for session {SessionId}", SessionId);
                    await DisconnectAsync("Control connection closed");
                    return;
                }

                Interlocked.Exchange(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);

                switch (packet.Type)
                {
                    case PacketType.KeyframeRequest:
                        _logger.LogDebug("Keyframe request received from session {SessionId}", SessionId);
                        KeyframeRequested?.Invoke();
                        break;

                    case PacketType.Pong:
                        var pong = PacketSerializer.DeserializePayload<PongPacket>(packet);
                        if (pong != null)
                        {
                            HandlePong(pong);
                        }
                        break;

                    case PacketType.Bye:
                        await DisconnectAsync("Viewer disconnected");
                        return;

                    default:
                        _logger.LogDebug("Ignoring control packet {Type} from session {SessionId}",
                            packet.Type, SessionId);
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Control loop failed for session {SessionId}", SessionId);
        }
        finally
        {
            _logger.LogDebug("Control loop ended for session {SessionId}", SessionId);
        }
    }

    /// <summary>
    /// Background task that pings the viewer and disconnects it when no control
    /// traffic has been seen for too long. This is the only liveness signal on
    /// the RTP media path: UDP sends to a vanished viewer succeed silently, so
    /// without this a dead viewer would hold its session (and trigger keyframe
    /// requests) forever (audit H2).
    /// </summary>
    private async Task HeartbeatMonitorAsync(CancellationToken cancellationToken)
    {
        // Ping every 5 s; a viewer is declared dead after 45 s without any
        // control packet (pong, keyframe request, bye). Generous enough to
        // survive brief Wi-Fi stalls without flapping the session.
        var pingInterval = TimeSpan.FromSeconds(5);
        var deadAfter = TimeSpan.FromSeconds(45);

        _logger.LogDebug("HeartbeatMonitorAsync started for session {SessionId}", SessionId);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(pingInterval, cancellationToken);

                var state = ConnectionState;
                if (state is not (ConnectionState.Streaming or ConnectionState.Degraded))
                {
                    break;
                }

                var silentFor = DateTime.UtcNow - new DateTime(
                    Interlocked.Read(ref _lastActivityUtcTicks), DateTimeKind.Utc);
                if (silentFor > deadAfter)
                {
                    _logger.LogWarning(
                        "Session {SessionId} heartbeat timeout: no control traffic for {Seconds:F0}s",
                        SessionId, silentFor.TotalSeconds);
                    await DisconnectAsync("Heartbeat timeout");
                    return;
                }

                var ping = new PingPacket
                {
                    Timestamp = DateTime.UtcNow.Ticks,
                    Sequence = Interlocked.Increment(ref _pingSequence)
                };

                try
                {
                    await SendPacketAsync(PacketType.Ping, ping, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or SocketException
                    or OperationCanceledException or ObjectDisposedException)
                {
                    _logger.LogDebug(ex, "Heartbeat ping failed for session {SessionId}", SessionId);
                    await DisconnectAsync("Heartbeat ping failed");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        finally
        {
            _logger.LogDebug("HeartbeatMonitorAsync ended for session {SessionId}", SessionId);
        }
    }

    /// <summary>
    /// Handles a pong packet received from the client.
    /// </summary>
    /// <param name="pongPacket">Pong packet received</param>
    public void HandlePong(PongPacket pongPacket)
    {
        _logger.LogDebug("Received pong from session {SessionId}, sequence {Sequence}", SessionId, pongPacket.Sequence);

        // RTT sample: PingTimestamp is this machine's clock (the heartbeat ping
        // was sent here), so the delta is a true round-trip time (audit E1).
        var rttTicks = DateTime.UtcNow.Ticks - pongPacket.PingTimestamp;
        if (rttTicks > 0 && rttTicks < TimeSpan.TicksPerMinute)
        {
            _metrics?.RecordRoundTripTime(rttTicks);
        }

        // If in Degraded state and pong received, transition back to Streaming
        if (ConnectionState == ConnectionState.Degraded)
        {
            SetState(ConnectionState.Streaming, "Pong received, connection recovered");
            _logger.LogInformation("Session {SessionId} recovered from Degraded state", SessionId);
        }
    }

    /// <summary>
    /// Transitions the connection state.
    /// </summary>
    /// <param name="newState">New state</param>
    /// <param name="reason">Reason for transition</param>
    public void SetState(ConnectionState newState, string reason = "")
    {
        var previousState = _stateMachine.CurrentState;
        if (!_stateMachine.TransitionTo(newState, reason))
        {
            _logger.LogWarning("Session {SessionId}: rejected state transition {PreviousState} -> {NewState} ({Reason})",
                SessionId, previousState, newState, reason);
            return;
        }

        _logger.LogDebug("Session {SessionId} state transition: {PreviousState} -> {NewState} ({Reason})",
            SessionId, previousState, newState, reason);
    }

    /// <summary>
    /// Gracefully disconnects the session with a Bye packet.
    /// Implements Requirements 24.3
    /// </summary>
    /// <param name="reason">Reason for disconnect</param>
    public async Task DisconnectAsync(string reason = "")
    {
        _logger.LogInformation("Disconnecting session {SessionId}: {Reason}", SessionId, reason);

        // Transition to Closing state
        SetState(ConnectionState.Closing, reason);

        try
        {
            // Send Bye packet
            var byePacket = new ByePacket
            {
                Reason = reason,
                UserInitiated = false
            };

            await SendPacketAsync(PacketType.Bye, byePacket);
            _logger.LogDebug("Sent Bye packet to session {SessionId}", SessionId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send Bye packet to session {SessionId}", SessionId);
        }

        // Dispose the session
        Dispose();
    }

    /// <summary>
    /// Disposes the client session and releases resources.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the client session.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || _disposed) return;

        _disposed = true;

        _logger.LogInformation("Disposing session {SessionId}", SessionId);

        // Cancel background tasks
        _cts.Cancel();

        // Complete channel writer
        _frameChannel.Writer.Complete();

        // Close the transport FIRST so blocked reads/writes unwind immediately;
        // the bounded waits below then return in milliseconds instead of
        // stalling the caller for seconds (audit M5).
        try { _networkStream?.Close(); } catch { }
        try { _tcpClient?.Close(); } catch { }

        // Wait for background tasks with tight bounds. Never wait on the task
        // that is calling Dispose (self-deadlock).
        try
        {
            _sendTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Task may have been cancelled
        }

        if (_heartbeatTask is { IsCompleted: false } && _heartbeatTask.Id != Task.CurrentId)
        {
            try { _heartbeatTask.Wait(TimeSpan.FromSeconds(2)); }
            catch (AggregateException) { }
        }

        if (_controlTask is { IsCompleted: false } && _controlTask.Id != Task.CurrentId)
        {
            try { _controlTask.Wait(TimeSpan.FromSeconds(1)); }
            catch (AggregateException) { }
        }

        // Dispose the media sender (releases UDP sockets for the RTP path).
        try
        {
            MediaSender?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error disposing media sender for session {SessionId}", SessionId);
        }

        // Dispose cancellation token source
        _cts.Dispose();

        // All writers have stopped at this point (tasks awaited above or cancelled),
        // so the write lock has no waiters left.
        _writeLock.Dispose();

        // Raise disconnected event
        Disconnected?.Invoke(this, new SessionDisconnectedEventArgs
        {
            SessionId = SessionId,
            RemoteEndPoint = RemoteEndPoint,
            BytesSent = BytesSent,
            ConnectionDuration = DateTime.UtcNow - _connectionTime
        });

        _logger.LogInformation("Session {SessionId} disposed", SessionId);
    }
}

/// <summary>
/// Event arguments for session disconnected event.
/// </summary>
public class SessionDisconnectedEventArgs : EventArgs
{
    /// <summary>
    /// Session ID that was disconnected.
    /// </summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>
    /// Remote endpoint of the disconnected client.
    /// </summary>
    public EndPoint RemoteEndPoint { get; set; } = null!;

    /// <summary>
    /// Total bytes sent during the session.
    /// </summary>
    public long BytesSent { get; set; }

    /// <summary>
    /// Duration of the connection.
    /// </summary>
    public TimeSpan ConnectionDuration { get; set; }
}
