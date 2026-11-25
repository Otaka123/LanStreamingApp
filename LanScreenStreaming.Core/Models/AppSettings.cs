using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Models;

/// <summary>
/// Root application settings container.
/// </summary>
public class AppSettings
{
    /// <summary>
    /// Last selected application mode. Default: Broadcast.
    /// </summary>
    [JsonPropertyName("lastMode")]
    public ApplicationMode LastMode { get; set; } = ApplicationMode.Broadcast;

    /// <summary>
    /// Broadcast mode settings.
    /// </summary>
    [JsonPropertyName("broadcast")]
    public BroadcastSettings Broadcast { get; set; } = new();

    /// <summary>
    /// Receive mode settings.
    /// </summary>
    [JsonPropertyName("receive")]
    public ReceiveSettings Receive { get; set; } = new();

    /// <summary>
    /// Window position and size settings.
    /// </summary>
    [JsonPropertyName("window")]
    public WindowSettings Window { get; set; } = new();

    /// <summary>
    /// Logging configuration settings.
    /// </summary>
    [JsonPropertyName("logging")]
    public LogSettings Logging { get; set; } = new();
}
