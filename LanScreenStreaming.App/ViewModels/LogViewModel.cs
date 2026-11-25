using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using LanScreenStreaming.Core.Logging;

namespace LanScreenStreaming.App.ViewModels;

/// <summary>
/// ViewModel for log viewing and management.
/// Implements Requirements 20.1-20.7
/// </summary>
public partial class LogViewModel : ObservableObject
{
    private readonly InMemoryLogSink _inMemoryLogSink;
    private readonly ILogger<LogViewModel> _logger;

    [ObservableProperty]
    private ObservableCollection<LogEntryViewModel> _logEntries = new();

    [ObservableProperty]
    private ObservableCollection<LogEntryViewModel> _filteredLogEntries = new();

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _autoScroll = true;

    [ObservableProperty]
    private bool _filterDebug = true;

    [ObservableProperty]
    private bool _filterInfo = true;

    [ObservableProperty]
    private bool _filterWarning = true;

    [ObservableProperty]
    private bool _filterError = true;

    [ObservableProperty]
    private bool _filterFatal = true;

    public LogViewModel(InMemoryLogSink inMemoryLogSink, ILogger<LogViewModel> logger)
    {
        _inMemoryLogSink = inMemoryLogSink ?? throw new ArgumentNullException(nameof(inMemoryLogSink));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Subscribe to log entry added event
        _inMemoryLogSink.LogEntryAdded += OnLogEntryAdded;

        // Load initial log entries
        LoadInitialEntries();

        _logger.LogInformation("LogViewModel initialized");
    }

    /// <summary>
    /// Loads initial log entries from the in-memory sink.
    /// </summary>
    private void LoadInitialEntries()
    {
        var entries = _inMemoryLogSink.GetAllEntries();
        foreach (var entry in entries)
        {
            AddLogEntry(entry);
        }
    }

    /// <summary>
    /// Handles log entry added event.
    /// </summary>
    private void OnLogEntryAdded(object? sender, LogEntry entry)
    {
        AddLogEntry(entry);
    }

    /// <summary>
    /// Adds a log entry to the collection.
    /// </summary>
    private void AddLogEntry(LogEntry entry)
    {
        var viewModel = new LogEntryViewModel
        {
            Timestamp = entry.Timestamp,
            Level = entry.Level,
            Message = entry.Message,
            Exception = entry.Exception
        };

        LogEntries.Add(viewModel);
        ApplyFilters();
    }

    /// <summary>
    /// Applies filters to the log entries.
    /// </summary>
    [RelayCommand]
    private void ApplyFilters()
    {
        FilteredLogEntries.Clear();

        foreach (var entry in LogEntries)
        {
            // Check level filter
            bool levelMatches = entry.Level switch
            {
                "Debug" => FilterDebug,
                "Information" => FilterInfo,
                "Warning" => FilterWarning,
                "Error" => FilterError,
                "Fatal" => FilterFatal,
                _ => true
            };

            if (!levelMatches)
                continue;

            // Check search text
            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                var searchText = SearchText.ToLower();
                var messageMatch = entry.Message?.ToLower().Contains(searchText) ?? false;
                var exceptionMatch = entry.Exception?.ToLower().Contains(searchText) ?? false;
                
                if (!messageMatch && !exceptionMatch)
                    continue;
            }

            FilteredLogEntries.Add(entry);
        }

        // Auto-scroll if enabled
        if (AutoScroll && FilteredLogEntries.Count > 0)
        {
            // The view will handle scrolling via data binding
        }
    }

    /// <summary>
    /// Exports logs to a file.
    /// Implements Requirements 20.6
    /// </summary>
    [RelayCommand]
    private void ExportLogs()
    {
        try
        {
            var saveFileDialog = new SaveFileDialog
            {
                Filter = "Text files (*.txt)|*.txt|Log files (*.log)|*.log|All files (*.*)|*.*",
                DefaultExt = "txt",
                FileName = $"lan-screen-streaming-logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt"
            };

            if (saveFileDialog.ShowDialog() == true)
            {
                var lines = FilteredLogEntries.Select(e => e.ToString());
                File.WriteAllLines(saveFileDialog.FileName, lines);

                _logger.LogInformation("Logs exported to {FileName}", saveFileDialog.FileName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export logs");
        }
    }

    /// <summary>
    /// Clears all log entries.
    /// Implements Requirements 20.6
    /// </summary>
    [RelayCommand]
    private void ClearLogs()
    {
        LogEntries.Clear();
        FilteredLogEntries.Clear();
        _inMemoryLogSink.Clear();

        _logger.LogInformation("Logs cleared");
    }
}

/// <summary>
/// View model for a log entry.
/// </summary>
public class LogEntryViewModel
{
    public DateTimeOffset Timestamp { get; set; }
    public string Level { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Exception { get; set; }

    public string FormattedTimestamp => Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff");

    public string LevelColor => Level switch
    {
        "Debug" => "#94A3B8",
        "Information" => "#2563EB",
        "Warning" => "#D97706",
        "Error" => "#DC2626",
        "Fatal" => "#991B1B",
        _ => "#334155"
    };

    public override string ToString()
    {
        var result = $"[{FormattedTimestamp}] [{Level}] {Message}";
        if (!string.IsNullOrEmpty(Exception))
        {
            result += $"\n{Exception}";
        }
        return result;
    }
}
