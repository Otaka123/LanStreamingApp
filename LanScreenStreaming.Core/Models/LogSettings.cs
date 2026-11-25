using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Models;

/// <summary>
/// Logging configuration settings.
/// </summary>
public class LogSettings
{
    /// <summary>
    /// Minimum log level to record. Default: Information.
    /// </summary>
    [JsonPropertyName("minimumLevel")]
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// Whether to write logs to file. Default: true.
    /// </summary>
    [JsonPropertyName("enableFileLogging")]
    public bool EnableFileLogging { get; set; } = true;

    /// <summary>
    /// Number of days to retain log files. Default: 7.
    /// </summary>
    [JsonPropertyName("retainedFileDays")]
    public int RetainedFileDays { get; set; } = 7;
}
