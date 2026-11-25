using System.Text.Json.Serialization;
using LanScreenStreaming.Core.Media;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// StreamConfig packet payload for stream configuration.
/// Sent from server to client after successful authentication.
/// </summary>
public class StreamConfigPacket
{
    /// <summary>
    /// Video width in pixels
    /// </summary>
    [JsonPropertyName("width")]
    public int Width { get; set; }

    /// <summary>
    /// Video height in pixels
    /// </summary>
    [JsonPropertyName("height")]
    public int Height { get; set; }

    /// <summary>
    /// Target framerate in frames per second
    /// </summary>
    [JsonPropertyName("framerate")]
    public int Framerate { get; set; }

    /// <summary>
    /// Target bitrate in bits per second
    /// </summary>
    [JsonPropertyName("bitrate")]
    public long Bitrate { get; set; }

    /// <summary>
    /// Codec profile (e.g., "H.264", "H.265")
    /// </summary>
    [JsonPropertyName("codec")]
    public string Codec { get; set; } = "H.264";

    /// <summary>
    /// Whether hardware encoding is used
    /// </summary>
    [JsonPropertyName("hardwareAccelerated")]
    public bool HardwareAccelerated { get; set; }

    // --- Optional media-plane negotiation (added in Phase 1, P1-02) ---
    // All fields are nullable and omitted when null so the legacy TCP path
    // stays wire-compatible with the original protocol.

    /// <summary>
    /// Negotiated media transport. Null/omitted for the legacy TCP path.
    /// </summary>
    [JsonPropertyName("transport")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TransportMode? Transport { get; set; }

    /// <summary>
    /// Server-side UDP media source port. Null when no media plane is negotiated.
    /// </summary>
    [JsonPropertyName("mediaPort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MediaPort { get; set; }

    /// <summary>
    /// RTP payload type for the H.264 stream (RFC 6184; default 96).
    /// </summary>
    [JsonPropertyName("payloadType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PayloadType { get; set; }

    /// <summary>
    /// RTP synchronization source identifier for this media stream.
    /// </summary>
    [JsonPropertyName("ssrc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? Ssrc { get; set; }

    /// <summary>
    /// H.264 RTP packetization mode (RFC 6184). 1 = non-interleaved.
    /// </summary>
    [JsonPropertyName("packetizationMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PacketizationMode { get; set; }
}
