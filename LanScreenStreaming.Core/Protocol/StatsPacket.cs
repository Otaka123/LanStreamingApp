using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// Stats packet payload for performance statistics.
/// Sent periodically to report streaming statistics.
/// </summary>
public class StatsPacket
{
    /// <summary>
    /// Current framerate in frames per second
    /// </summary>
    [JsonPropertyName("framerate")]
    public double Framerate { get; set; }

    /// <summary>
    /// Current bitrate in bits per second
    /// </summary>
    [JsonPropertyName("bitrate")]
    public long Bitrate { get; set; }

    /// <summary>
    /// Total frames sent/received
    /// </summary>
    [JsonPropertyName("totalFrames")]
    public long TotalFrames { get; set; }

    /// <summary>
    /// Total dropped frames
    /// </summary>
    [JsonPropertyName("droppedFrames")]
    public long DroppedFrames { get; set; }

    /// <summary>
    /// Average latency in milliseconds
    /// </summary>
    [JsonPropertyName("averageLatency")]
    public double AverageLatency { get; set; }

    /// <summary>
    /// Total bytes sent/received
    /// </summary>
    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }
}
