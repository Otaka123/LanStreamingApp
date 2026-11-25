using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// KeyframeRequest packet payload. Sent from client to server when the viewer's
/// media receiver lost data and needs a fresh IDR to resume decoding. The server
/// translates it into an encoder keyframe request for that session.
/// </summary>
public class KeyframeRequestPacket
{
    /// <summary>
    /// Optional human-readable reason for the request (diagnostics only).
    /// </summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}
