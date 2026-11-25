using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// Hello packet payload for initial handshake.
/// Sent from client to server to initiate connection.
/// </summary>
public class HelloPacket
{
    /// <summary>
    /// Client version string (e.g., "1.0.0")
    /// </summary>
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    /// <summary>
    /// Client hostname for identification
    /// </summary>
    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    /// <summary>
    /// Maximum resolution supported by client (width)
    /// </summary>
    [JsonPropertyName("maxWidth")]
    public int MaxWidth { get; set; } = 1920;

    /// <summary>
    /// Maximum resolution supported by client (height)
    /// </summary>
    [JsonPropertyName("maxHeight")]
    public int MaxHeight { get; set; } = 1080;
}

/// <summary>
/// HelloAck packet payload for handshake acknowledgment.
/// Sent from server to client to acknowledge Hello packet.
/// </summary>
public class HelloAckPacket
{
    /// <summary>
    /// Server version string
    /// </summary>
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    /// <summary>
    /// Server hostname for identification
    /// </summary>
    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;
}
