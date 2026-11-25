using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// MediaReady packet payload. Sent from client to server after a separate media
/// plane (RTP/UDP) has been negotiated in <see cref="StreamConfigPacket"/>, so the
/// server learns the viewer's UDP endpoint to send RTP to. Not sent on the legacy
/// TCP path.
/// </summary>
public class MediaReadyPacket
{
    /// <summary>
    /// UDP port the viewer bound to receive RTP media on.
    /// </summary>
    [JsonPropertyName("viewerUdpPort")]
    public int ViewerUdpPort { get; set; }
}
