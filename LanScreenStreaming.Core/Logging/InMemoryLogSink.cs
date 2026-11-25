using Serilog.Core;
using Serilog.Events;
using System.Collections.Concurrent;

namespace LanScreenStreaming.Core.Logging;

/// <summary>
/// Serilog sink that stores log events in a thread-safe circular buffer limited to 500 entries.
/// Provides access for UI integration.
/// </summary>
public class InMemoryLogSink : ILogEventSink, IDisposable
{
    private const int MaxLogEntries = 500;
    private readonly ConcurrentQueue<LogEntry> _logQueue;
    private readonly object _lock = new();
    
    /// <summary>
    /// Event raised when a new log entry is added.
    /// </summary>
    public event EventHandler<LogEntry>? LogEntryAdded;

    public InMemoryLogSink()
    {
        _logQueue = new ConcurrentQueue<LogEntry>();
    }

    /// <summary>
    /// Emits a log event to the in-memory sink.
    /// </summary>
    public void Emit(LogEvent logEvent)
    {
        if (logEvent == null) return;

        var logEntry = new LogEntry
        {
            Timestamp = logEvent.Timestamp,
            Level = logEvent.Level.ToString(),
            Message = logEvent.RenderMessage(),
            Exception = logEvent.Exception?.ToString(),
            Properties = logEvent.Properties
                .ToDictionary(
                    kvp => kvp.Key, 
                    kvp => kvp.Value.ToString()
                )
        };

        // Thread-safe addition with circular buffer behavior
        lock (_lock)
        {
            _logQueue.Enqueue(logEntry);
            
            // Maintain circular buffer - remove oldest if exceeds max
            while (_logQueue.Count > MaxLogEntries)
            {
                _logQueue.TryDequeue(out _);
            }
        }

        // Raise event for subscribers (typically UI will subscribe)
        LogEntryAdded?.Invoke(this, logEntry);
    }

    /// <summary>
    /// Gets all current log entries as a read-only list.
    /// </summary>
    public IReadOnlyList<LogEntry> GetAllEntries()
    {
        lock (_lock)
        {
            return _logQueue.ToList();
        }
    }

    /// <summary>
    /// Clears all log entries from the buffer.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            while (_logQueue.TryDequeue(out _)) { }
        }
    }

    public void Dispose()
    {
        // No unmanaged resources to dispose
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Represents a single log entry with structured information.
/// </summary>
public class LogEntry
{
    /// <summary>
    /// Timestamp when the log event occurred.
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }
    
    /// <summary>
    /// Log level (Verbose, Debug, Information, Warning, Error, Fatal).
    /// </summary>
    public string Level { get; set; } = string.Empty;
    
    /// <summary>
    /// Formatted log message.
    /// </summary>
    public string Message { get; set; } = string.Empty;
    
    /// <summary>
    /// Exception information if present.
    /// </summary>
    public string? Exception { get; set; }
    
    /// <summary>
    /// Additional structured properties from the log event.
    /// </summary>
    public Dictionary<string, string> Properties { get; set; } = new();
    
    /// <summary>
    /// Formatted string representation for display.
    /// </summary>
    public override string ToString()
    {
        var result = $"[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{Level}] {Message}";
        if (!string.IsNullOrEmpty(Exception))
        {
            result += $"\n{Exception}";
        }
        return result;
    }
}
