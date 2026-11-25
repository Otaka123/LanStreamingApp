using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Models;

/// <summary>
/// Video encoding configuration settings.
/// </summary>
public class EncodingSettings
{
    /// <summary>
    /// Video bitrate in bits per second. Default: 5,000,000 (5 Mbps).
    /// </summary>
    [JsonPropertyName("bitrate")]
    public int Bitrate { get; set; } = 5_000_000;

    /// <summary>
    /// Video framerate in frames per second. Default: 30.
    /// </summary>
    [JsonPropertyName("framerate")]
    public int Framerate { get; set; } = 24;

    /// <summary>
    /// Video width in pixels. Null means use monitor native resolution.
    /// </summary>
    [JsonPropertyName("width")]
    public int? Width { get; set; }

    /// <summary>
    /// Video height in pixels. Null means use monitor native resolution.
    /// </summary>
    [JsonPropertyName("height")]
    public int? Height { get; set; }

    /// <summary>
    /// Whether to use hardware encoding (GPU acceleration). Default: true.
    /// </summary>
    [JsonPropertyName("useHardwareEncoding")]
    public bool UseHardwareEncoding { get; set; } = true;
}
