using LanScreenStreaming.Services.Logging;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Tests for the Serilog logging infrastructure.
/// </summary>
public class LoggingTests
{
    /// <summary>
    /// Test that InMemoryLogSink maintains circular buffer of 500 entries.
    /// </summary>
    public static void TestCircularBuffer()
    {
        var sink = new InMemoryLogSink();
        
        // Create a Serilog logger that writes to the sink
        var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();

        // Add 600 log entries (should only keep last 500)
        for (int i = 0; i < 600; i++)
        {
            logger.Information("Test message {Index}", i);
        }

        // Verify only 500 entries are kept
        var entries = sink.LogEntries;
        Console.WriteLine($"Log entries count: {entries.Count}");
        Console.WriteLine($"Expected: 500");
        Console.WriteLine($"First message index: {entries.First().Message}");
        Console.WriteLine($"Last message index: {entries.Last().Message}");
        
        if (entries.Count == 500)
        {
            Console.WriteLine("\u2713 Circular buffer limit working correctly!");
        }
        else
        {
            Console.WriteLine("\u2717 Circular buffer limit NOT working - found {entries.Count} entries");
        }
    }

    /// <summary>
    /// Test that log levels are correctly mapped.
    /// </summary>
    public static void TestLogLevels()
    {
        var sink = new InMemoryLogSink();
        
        var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(sink)
            .CreateLogger();

        logger.Verbose("Verbose message");
        logger.Debug("Debug message");
        logger.Information("Information message");
        logger.Warning("Warning message");
        logger.Error("Error message");
        logger.Fatal("Fatal message");

        var entries = sink.LogEntries;
        Console.WriteLine($"\nLog levels test:");
        foreach (var entry in entries)
        {
            Console.WriteLine($"  {entry.Level}: {entry.Message}");
        }

        if (entries.Count == 6)
        {
            Console.WriteLine("\u2713 All log levels captured correctly!");
        }
        else
        {
            Console.WriteLine($"\u2717 Expected 6 log levels, found {entries.Count}");
        }
    }

    /// <summary>
    /// Test that LoggingService provides access to logs.
    /// </summary>
    public static void TestLoggingService()
    {
        var sink = new InMemoryLogSink();
        
        var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();

        // Create a Microsoft.Extensions.Logging.ILogger for LoggingService
        var loggerFactory = LoggerFactory.Create(builder => builder.AddSerilog(logger));
        var msLogger = loggerFactory.CreateLogger<LoggingService>();

        var loggingService = new LoggingService(sink, msLogger);

        // Add some log entries
        logger.Information("Test message 1");
        logger.Warning("Test message 2");
        logger.Error("Test message 3");

        var allLogs = loggingService.LogEntries;
        Console.WriteLine($"\nLoggingService test:");
        Console.WriteLine($"  Total logs: {allLogs.Count}");

        // Test filtering
        var warningsAndErrors = loggingService.GetLogsByLevel(LogLevel.Warning);
        Console.WriteLine($"  Warnings and above: {warningsAndErrors.Count()}");

        // Test search
        var searchResults = loggingService.SearchLogs("message 2");
        Console.WriteLine($"  Search results for 'message 2': {searchResults.Count()}");

        if (allLogs.Count >= 3 && warningsAndErrors.Count() == 2 && searchResults.Count() == 1)
        {
            Console.WriteLine("\u2713 LoggingService working correctly!");
        }
        else
        {
            Console.WriteLine($"\u2717 LoggingService test failed");
        }
    }

    public static void Main(string[] args)
    {
        Console.WriteLine("=== Serilog Logging Infrastructure Tests ===\n");
        
        TestCircularBuffer();
        TestLogLevels();
        TestLoggingService();
        
        Console.WriteLine("\n=== Tests Complete ===");
    }
}
