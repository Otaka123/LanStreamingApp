using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using LanScreenStreaming.Core.Diagnostics;
using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Protocol;

namespace LanScreenStreaming.Core.Session;

/// <summary>
/// Manages multiple client sessions for streaming.
/// Implements Requirements 7.1-7.2, 7.5
/// </summary>
public class SessionManager : IDisposable
{
    private readonly ILogger<SessionManager> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ConcurrentDictionary<string, ClientSession> _sessions;
    private readonly HashSet<IPAddress> _blockedIpAddresses;
    private readonly ConcurrentDictionary<IPAddress, List<DateTime>> _connectionAttempts;

    // Expiry time of temporary (time-out) blocks, so an automatic unblock never
    // removes a block that was later applied permanently.
    private readonly ConcurrentDictionary<IPAddress, DateTime> _timedBlockExpiry;
    private readonly object _lock = new();
    private bool _disposed;

    /// <summary>
    /// Rate limiting: maximum connection attempts per IP per minute.
    /// </summary>
    private const int MaxConnectionAttemptsPerMinute = 5;

    /// <summary>
    /// Rate limiting: temporary block duration in minutes.
    /// </summary>
    private const int TemporaryBlockDurationMinutes = 5;

    /// <summary>
    /// Maximum number of concurrent clients allowed.
    /// </summary>
    public int MaxClients { get; set; } = 5;

    /// <summary>
    /// Media transport used for video distribution. Defaults to <see cref="TransportMode.Rtp"/>.
    /// </summary>
    public TransportMode TransportMode { get; set; } = TransportMode.Rtp;

    /// <summary>
    /// Gets the current number of active sessions.
    /// </summary>
    public int ActiveSessionCount => _sessions.Count;

    /// <summary>
    /// Event raised when a session is added.
    /// </summary>
    public event EventHandler<SessionEventArgs>? SessionAdded;

    /// <summary>
    /// Event raised when a session is removed.
    /// </summary>
    public event EventHandler<SessionEventArgs>? SessionRemoved;

    /// <summary>
    /// Initializes a new instance of SessionManager.
    /// </summary>
    /// <param name="logger">Logger instance</param>
    /// <param name="loggerFactory">Logger factory for creating child loggers</param>
    /// <param name="metrics">Optional metrics store for diagnostics.</param>
    public SessionManager(ILogger<SessionManager> logger, ILoggerFactory loggerFactory, StreamingMetrics? metrics = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        Metrics = metrics;
        _sessions = new ConcurrentDictionary<string, ClientSession>();
        _blockedIpAddresses = new HashSet<IPAddress>();
        _connectionAttempts = new ConcurrentDictionary<IPAddress, List<DateTime>>();
        _timedBlockExpiry = new ConcurrentDictionary<IPAddress, DateTime>();
        _logger.LogInformation("SessionManager initialized");
    }

    /// <summary>
    /// Optional metrics store shared with the media senders (Section 4.10).
    /// </summary>
    public StreamingMetrics? Metrics { get; }

    /// <summary>
    /// Creates a new session for a TCP client.
    /// Implements Requirements 7.6-7.7, 14.1-14.6
    /// </summary>
    /// <param name="tcpClient">TCP client for the connection</param>
    /// <param name="networkStream">Optional pre-established stream (e.g. TLS)</param>
    /// <returns>Created client session</returns>
    public async Task<ClientSession> CreateSessionAsync(TcpClient tcpClient, Stream? networkStream = null)
    {
        if (tcpClient == null)
            throw new ArgumentNullException(nameof(tcpClient));

        // Get client IP address
        var clientEndPoint = tcpClient.Client.RemoteEndPoint as IPEndPoint;
        if (clientEndPoint == null)
        {
            throw new InvalidOperationException("Unable to determine client IP address");
        }

        var clientIp = clientEndPoint.Address;

        lock (_lock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SessionManager));

            // Check if IP is blocked
            if (_blockedIpAddresses.Contains(clientIp))
            {
                _logger.LogWarning("Connection rejected: IP {ClientIp} is blocked", clientIp);
                throw new InvalidOperationException($"IP address {clientIp} is blocked");
            }

            // Check rate limiting
            if (!CheckRateLimit(clientIp))
            {
                _logger.LogWarning("Connection rejected: IP {ClientIp} exceeded rate limit", clientIp);
                throw new InvalidOperationException($"Connection rate limit exceeded for IP {clientIp}");
            }

            // Only fully-handshaked sessions count toward the viewer limit;
            // half-open handshakes get their own bounded allowance so stalled
            // clients cannot starve real viewers (audit C3).
            var established = 0;
            var pendingHandshake = 0;
            foreach (var existing in _sessions.Values)
            {
                if (existing.ConnectionState is ConnectionState.Handshaking or ConnectionState.Disconnected)
                {
                    pendingHandshake++;
                }
                else
                {
                    established++;
                }
            }

            if (established >= MaxClients)
            {
                _logger.LogWarning("Connection rejected: Maximum client limit ({MaxClients}) reached", MaxClients);
                throw new InvalidOperationException($"Maximum client limit ({MaxClients}) reached");
            }

            if (pendingHandshake >= MaxClients)
            {
                _logger.LogWarning("Connection rejected: too many pending handshakes ({MaxClients})", MaxClients);
                throw new InvalidOperationException("Too many pending handshakes");
            }
        }

        var session = new ClientSession(tcpClient, _loggerFactory.CreateLogger<ClientSession>(), networkStream, Metrics);
        
        // Subscribe to session disconnected event
        session.Disconnected += OnSessionDisconnected;

        // Add to sessions dictionary
        _sessions.TryAdd(session.SessionId, session);

        _logger.LogInformation("Session created: {SessionId} from {RemoteEndPoint}. Total sessions: {Count}", 
            session.SessionId, session.RemoteEndPoint, _sessions.Count);

        // Raise session added event
        SessionAdded?.Invoke(this, new SessionEventArgs { SessionId = session.SessionId });

        return session;
    }

    /// <summary>
    /// Gets a session by ID.
    /// </summary>
    /// <param name="sessionId">Session ID</param>
    /// <returns>Client session if found, null otherwise</returns>
    public ClientSession? GetSession(string sessionId)
    {
        _sessions.TryGetValue(sessionId, out var session);
        return session;
    }

    /// <summary>
    /// Gets all active sessions.
    /// </summary>
    /// <returns>ReadOnly collection of active sessions</returns>
    public IReadOnlyCollection<ClientSession> GetAllSessions()
    {
        return _sessions.Values.ToList().AsReadOnly();
    }

    /// <summary>
    /// Checks if an IP address is blocked.
    /// </summary>
    /// <param name="ipAddress">IP address to check</param>
    /// <returns>True if blocked, false otherwise</returns>
    public bool IsIpBlocked(IPAddress ipAddress)
    {
        lock (_lock)
        {
            return _blockedIpAddresses.Contains(ipAddress);
        }
    }

    /// <summary>
    /// Blocks an IP address from connecting.
    /// </summary>
    /// <param name="ipAddress">IP address to block</param>
    public void BlockIpAddress(IPAddress ipAddress)
    {
        lock (_lock)
        {
            if (_blockedIpAddresses.Add(ipAddress))
            {
                _logger.LogWarning("IP address {IpAddress} blocked", ipAddress);
            }
        }
    }

    /// <summary>
    /// Blocks an IP address for a limited duration, after which it is unblocked
    /// automatically. While blocked the IP cannot establish a new session.
    /// </summary>
    /// <param name="ipAddress">IP address to block</param>
    /// <param name="duration">How long the block lasts</param>
    public void BlockIpAddressFor(IPAddress ipAddress, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            duration = TimeSpan.FromMinutes(1);
        }

        var expiresAt = DateTime.UtcNow.Add(duration);
        _timedBlockExpiry[ipAddress] = expiresAt;
        BlockIpAddress(ipAddress);

        _logger.LogInformation("IP address {IpAddress} timed out until {ExpiresAt:HH:mm:ss}", ipAddress, expiresAt);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(duration);

                // Only lift the block if no newer/permanent block replaced it.
                if (_timedBlockExpiry.TryGetValue(ipAddress, out var current) &&
                    current == expiresAt &&
                    _timedBlockExpiry.TryRemove(ipAddress, out _))
                {
                    UnblockIpAddress(ipAddress);
                    _logger.LogInformation("Time-out expired for IP address {IpAddress}", ipAddress);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to clear time-out for IP address {IpAddress}", ipAddress);
            }
        });
    }

    /// <summary>
    /// Unblocks an IP address.
    /// </summary>
    /// <param name="ipAddress">IP address to unblock</param>
    public void UnblockIpAddress(IPAddress ipAddress)
    {
        lock (_lock)
        {
            _timedBlockExpiry.TryRemove(ipAddress, out _);
            if (_blockedIpAddresses.Remove(ipAddress))
            {
                _logger.LogInformation("IP address {IpAddress} unblocked", ipAddress);
            }
        }
    }

    /// <summary>
    /// Gets all blocked IP addresses.
    /// </summary>
    /// <returns>ReadOnly collection of blocked IP addresses</returns>
    public IReadOnlyCollection<IPAddress> GetBlockedIpAddresses()
    {
        lock (_lock)
        {
            return _blockedIpAddresses.ToList().AsReadOnly();
        }
    }

    /// <summary>
    /// Checks rate limit for connection attempts from an IP.
    /// </summary>
    /// <param name="ipAddress">IP address to check</param>
    /// <returns>True if within rate limit, false if exceeded</returns>
    private bool CheckRateLimit(IPAddress ipAddress)
    {
        var now = DateTime.UtcNow;
        var oneMinuteAgo = now.AddMinutes(-1);

        // Get or create connection attempts list for this IP
        var attempts = _connectionAttempts.AddOrUpdate(
            ipAddress,
            _ => new List<DateTime> { now },
            (_, existing) =>
            {
                // Remove attempts older than 1 minute
                existing.RemoveAll(t => t < oneMinuteAgo);
                existing.Add(now);
                return existing;
            });

        // Check if exceeded rate limit
        if (attempts.Count > MaxConnectionAttemptsPerMinute)
        {
            // Temporarily block the IP
            _blockedIpAddresses.Add(ipAddress);
            
            // Schedule unblock after temporary block duration
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMinutes(TemporaryBlockDurationMinutes));
                UnblockIpAddress(ipAddress);
            });

            return false;
        }

        return true;
    }

    /// <summary>
    /// Broadcasts an encoded access unit to all active sessions through each
    /// viewer's media sender, so the TCP and RTP paths share one call site.
    /// </summary>
    /// <param name="accessUnit">Encoded access unit to broadcast.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task BroadcastToAllAsync(EncodedFrame accessUnit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accessUnit);

        // Only sessions that finished the handshake may receive frames. Streaming
        // to a session that is still handshaking would interleave frame bytes with
        // the handshake packets on the same stream and corrupt both.
        var sessions = GetAllSessions()
            .Where(s => s.ConnectionState is ConnectionState.Streaming or ConnectionState.Degraded)
            .ToList();

        if (sessions.Count == 0)
        {
            return;
        }

        // One access unit is being distributed to the viewers this frame.
        Metrics?.RecordDistribution();

        var tasks = sessions.Select(session => session.MediaSender.SendAccessUnitAsync(accessUnit, cancellationToken));

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error broadcasting frame to some sessions");
        }
    }

    /// <summary>
    /// Disconnects a specific session.
    /// </summary>
    /// <param name="sessionId">Session ID to disconnect</param>
    /// <param name="reason">Reason for disconnect</param>
    public async Task DisconnectSessionAsync(string sessionId, string reason = "")
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            _logger.LogInformation("Disconnecting session {SessionId}: {Reason}", sessionId, reason);
            
            // Unsubscribe from events
            session.Disconnected -= OnSessionDisconnected;
            
            // Disconnect the session
            await session.DisconnectAsync(reason);

            // Raise session removed event
            SessionRemoved?.Invoke(this, new SessionEventArgs { SessionId = sessionId });
        }
        else
        {
            _logger.LogWarning("Session {SessionId} not found for disconnect", sessionId);
        }
    }

    /// <summary>
    /// Gracefully disconnects all active sessions.
    /// </summary>
    /// <param name="reason">Reason for disconnect</param>
    public async Task DisconnectAllAsync(string reason = "Server shutdown")
    {
        _logger.LogInformation("Disconnecting all sessions: {Reason}", reason);

        var sessionIds = _sessions.Keys.ToList();
        var tasks = sessionIds.Select(id => DisconnectSessionAsync(id, reason));

        await Task.WhenAll(tasks);

        _logger.LogInformation("All sessions disconnected. Total: {Count}", sessionIds.Count);
    }

    /// <summary>
    /// Handles session disconnected event.
    /// </summary>
    private void OnSessionDisconnected(object? sender, SessionDisconnectedEventArgs e)
    {
        _logger.LogInformation("Session disconnected: {SessionId} from {RemoteEndPoint}, bytes sent: {BytesSent}, duration: {Duration}",
            e.SessionId, e.RemoteEndPoint, e.BytesSent, e.ConnectionDuration);

        // Remove from sessions dictionary
        _sessions.TryRemove(e.SessionId, out _);

        // Raise session removed event
        SessionRemoved?.Invoke(this, new SessionEventArgs { SessionId = e.SessionId });
    }

    /// <summary>
    /// Disposes the session manager and all sessions.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the session manager.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || _disposed) return;

        _logger.LogInformation("Disposing SessionManager");

        lock (_lock)
        {
            _disposed = true;
        }

        // Disconnect all sessions synchronously
        var sessions = GetAllSessions();
        foreach (var session in sessions)
        {
            try
            {
                session.Disconnected -= OnSessionDisconnected;
                session.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error disposing session {SessionId}", session.SessionId);
            }
        }

        _sessions.Clear();

        _logger.LogInformation("SessionManager disposed");
    }
}

/// <summary>
/// Event arguments for session events.
/// </summary>
public class SessionEventArgs : EventArgs
{
    /// <summary>
    /// Session ID.
    /// </summary>
    public string SessionId { get; set; } = string.Empty;
}
