using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// Bye packet payload for graceful disconnect.
/// Sent when closing connection to inform the other party.
/// </summary>
public class ByePacket
{
    /// <summary>
    /// Reason for disconnect
    /// </summary>
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// Whether the disconnect is initiated by user
    /// </summary>
    [JsonPropertyName("userInitiated")]
    public bool UserInitiated { get; set; }
}
