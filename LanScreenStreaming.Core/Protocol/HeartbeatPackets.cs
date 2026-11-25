using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// Ping packet payload for heartbeat.
/// Sent periodically to check connection health.
/// </summary>
public class PingPacket
{
    /// <summary>
    /// Timestamp when ping was sent
    /// </summary>
    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }

    /// <summary>
    /// Sequence number for ping/pong matching
    /// </summary>
    [JsonPropertyName("sequence")]
    public int Sequence { get; set; }
}

/// <summary>
/// Pong packet payload for heartbeat response.
/// Sent in response to Ping packet.
/// </summary>
public class PongPacket
{
    /// <summary>
    /// Timestamp from original ping packet
    /// </summary>
    [JsonPropertyName("pingTimestamp")]
    public long PingTimestamp { get; set; }

    /// <summary>
    /// Timestamp when pong was sent
    /// </summary>
    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }

    /// <summary>
    /// Sequence number matching the ping
    /// </summary>
    [JsonPropertyName("sequence")]
    public int Sequence { get; set; }
}
