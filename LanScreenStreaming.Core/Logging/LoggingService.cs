using Microsoft.Extensions.Logging;

namespace LanScreenStreaming.Core.Logging;

/// <summary>
/// Service for managing application logging and providing access to the in-memory log sink.
/// </summary>
public class LoggingService
{
    private readonly InMemoryLogSink _inMemorySink;
    private readonly ILogger<LoggingService> _logger;

    /// <summary>
    /// Gets the in-memory log sink for UI access to log entries.
    /// </summary>
    public InMemoryLogSink InMemorySink => _inMemorySink;

    public LoggingService(InMemoryLogSink inMemorySink, ILogger<LoggingService> logger)
    {
        _inMemorySink = inMemorySink ?? throw new ArgumentNullException(nameof(inMemorySink));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        
        _logger.LogInformation("LoggingService initialized");
    }

    /// <summary>
    /// Exports the current log entries to a file.
    /// </summary>
    /// <param name="filePath">Path where the log file should be saved.</param>
    public async Task ExportLogsAsync(string filePath)
    {
        try
        {
            var entries = _inMemorySink.GetAllEntries();
            var lines = entries.Select(e => e.ToString());
            
            await File.WriteAllLinesAsync(filePath, lines);
            
            _logger.LogInformation("Exported {Count} log entries to {FilePath}", entries.Count, filePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export logs to {FilePath}", filePath);
            throw;
        }
    }

    /// <summary>
    /// Clears all in-memory log entries.
    /// </summary>
    public void ClearLogs()
    {
        _inMemorySink.Clear();
        _logger.LogInformation("In-memory logs cleared");
    }

    /// <summary>
    /// Gets the current count of log entries in memory.
    /// </summary>
    public int GetLogCount()
    {
        return _inMemorySink.GetAllEntries().Count;
    }
}
