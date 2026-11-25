using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// VideoFrame packet payload for video frame data.
/// Sent from server to client containing encoded video frame.
/// </summary>
public class VideoFramePacket
{
    /// <summary>
    /// Encoded video frame data (H.264/H.265 NAL units)
    /// </summary>
    [JsonPropertyName("data")]
    public byte[] Data { get; set; } = Array.Empty<byte>();

    /// <summary>
    /// Whether this frame is a keyframe (I-frame)
    /// </summary>
    [JsonPropertyName("isKeyframe")]
    public bool IsKeyframe { get; set; }

    /// <summary>
    /// Frame number for sequence tracking
    /// </summary>
    [JsonPropertyName("frameNumber")]
    public long FrameNumber { get; set; }

    /// <summary>
    /// Capture timestamp in ticks (100-nanosecond intervals since 01/01/0001)
    /// </summary>
    [JsonPropertyName("captureTimestamp")]
    public long CaptureTimestamp { get; set; }

    /// <summary>
    /// Frame size in bytes
    /// </summary>
    [JsonPropertyName("size")]
    public long Size => Data.Length;
}
