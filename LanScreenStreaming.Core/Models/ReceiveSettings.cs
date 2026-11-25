using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Models;

/// <summary>
/// Receive mode configuration settings.
/// </summary>
public class ReceiveSettings
{
    /// <summary>
    /// Last connected broadcaster IP address.
    /// </summary>
    [JsonPropertyName("lastBroadcasterIp")]
    public string? LastBroadcasterIp { get; set; }

    /// <summary>
    /// Last connected broadcaster port. Default: 9876.
    /// </summary>
    [JsonPropertyName("lastBroadcasterPort")]
    public int LastBroadcasterPort { get; set; } = 9876;

    /// <summary>
    /// Whether to automatically reconnect on connection loss. Default: true.
    /// </summary>
    [JsonPropertyName("autoReconnect")]
    public bool AutoReconnect { get; set; } = true;

    /// <summary>
    /// Whether to use hardware decoding (GPU acceleration). Default: true.
    /// </summary>
    [JsonPropertyName("useHardwareDecoding")]
    public bool UseHardwareDecoding { get; set; } = true;
}
