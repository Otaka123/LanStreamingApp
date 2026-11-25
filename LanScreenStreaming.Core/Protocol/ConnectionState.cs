namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// Enumeration of connection states for the streaming session.
/// Implements Requirements 23.1-23.4
/// </summary>
public enum ConnectionState
{
    /// <summary>
    /// Not connected
    /// </summary>
    Disconnected,

    /// <summary>
    /// Establishing TCP connection
    /// </summary>
    Connecting,

    /// <summary>
    /// Performing initial handshake
    /// </summary>
    Handshaking,

    /// <summary>
    /// Authenticating with PIN
    /// </summary>
    Authenticating,

    /// <summary>
    /// Actively streaming video
    /// </summary>
    Streaming,

    /// <summary>
    /// Streaming with degraded performance (e.g., high latency)
    /// </summary>
    Degraded,

    /// <summary>
    /// Gracefully closing connection
    /// </summary>
    Closing,

    /// <summary>
    /// Error state, attempting recovery
    /// </summary>
    Error,

    /// <summary>
    /// Attempting to reconnect after connection loss
    /// </summary>
    Reconnecting
}

/// <summary>
/// State machine for managing connection state transitions.
/// Implements Requirements 23.1-23.4
/// </summary>
public class ConnectionStateMachine
{
    private ConnectionState _currentState = ConnectionState.Disconnected;
    private readonly object _lock = new();

    /// <summary>
    /// Event raised when connection state changes.
    /// </summary>
    public event EventHandler<StateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Gets the current connection state.
    /// </summary>
    public ConnectionState CurrentState
    {
        get
        {
            lock (_lock)
            {
                return _currentState;
            }
        }
    }

    /// <summary>
    /// Transitions to a new state with logging.
    /// </summary>
    /// <param name="newState">New state to transition to</param>
    /// <param name="reason">Reason for state transition</param>
    /// <returns>True if transition was valid, false otherwise</returns>
    public bool TransitionTo(ConnectionState newState, string reason = "")
    {
        lock (_lock)
        {
            if (!IsValidTransition(_currentState, newState))
            {
                return false;
            }

            var previousState = _currentState;
            _currentState = newState;

            // Raise state changed event
            StateChanged?.Invoke(this, new StateChangedEventArgs
            {
                PreviousState = previousState,
                NewState = newState,
                Reason = reason,
                Timestamp = DateTime.UtcNow
            });

            return true;
        }
    }

    /// <summary>
    /// Validates if a state transition is allowed.
    /// </summary>
    private static bool IsValidTransition(ConnectionState from, ConnectionState to)
    {
        // Allow staying in same state
        if (from == to)
            return true;

        // Valid transitions based on state machine logic
        return (from, to) switch
        {
            // From Disconnected
            (ConnectionState.Disconnected, ConnectionState.Connecting) => true,
            (ConnectionState.Disconnected, ConnectionState.Handshaking) => true,
            (ConnectionState.Disconnected, ConnectionState.Reconnecting) => true,

            // From Connecting
            (ConnectionState.Connecting, ConnectionState.Handshaking) => true,
            (ConnectionState.Connecting, ConnectionState.Error) => true,
            (ConnectionState.Connecting, ConnectionState.Disconnected) => true,

            // From Handshaking
            // No-PIN sessions skip authentication and go straight to Streaming.
            (ConnectionState.Handshaking, ConnectionState.Streaming) => true,
            (ConnectionState.Handshaking, ConnectionState.Authenticating) => true,
            (ConnectionState.Handshaking, ConnectionState.Error) => true,
            (ConnectionState.Handshaking, ConnectionState.Disconnected) => true,

            // From Authenticating
            (ConnectionState.Authenticating, ConnectionState.Streaming) => true,
            (ConnectionState.Authenticating, ConnectionState.Error) => true,
            (ConnectionState.Authenticating, ConnectionState.Disconnected) => true,

            // From Streaming
            (ConnectionState.Streaming, ConnectionState.Degraded) => true,
            (ConnectionState.Streaming, ConnectionState.Error) => true,
            (ConnectionState.Streaming, ConnectionState.Closing) => true,

            // From Degraded
            (ConnectionState.Degraded, ConnectionState.Streaming) => true,
            (ConnectionState.Degraded, ConnectionState.Error) => true,
            (ConnectionState.Degraded, ConnectionState.Closing) => true,

            // From Error
            (ConnectionState.Error, ConnectionState.Reconnecting) => true,
            (ConnectionState.Error, ConnectionState.Disconnected) => true,

            // From Reconnecting
            (ConnectionState.Reconnecting, ConnectionState.Connecting) => true,
            (ConnectionState.Reconnecting, ConnectionState.Disconnected) => true,

            // From Closing
            (ConnectionState.Closing, ConnectionState.Disconnected) => true,

            // All other transitions are invalid
            _ => false
        };
    }

    /// <summary>
    /// Resets the state machine to Disconnected.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _currentState = ConnectionState.Disconnected;
        }
    }
}

/// <summary>
/// Event arguments for state changed event.
/// </summary>
public class StateChangedEventArgs : EventArgs
{
    /// <summary>
    /// Previous state before transition.
    /// </summary>
    public ConnectionState PreviousState { get; set; }

    /// <summary>
    /// New state after transition.
    /// </summary>
    public ConnectionState NewState { get; set; }

    /// <summary>
    /// Reason for the state transition.
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// Timestamp when the transition occurred.
    /// </summary>
    public DateTime Timestamp { get; set; }
}
