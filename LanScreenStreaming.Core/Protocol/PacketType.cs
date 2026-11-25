namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// Enumeration of packet types for the custom binary protocol.
/// Implements Requirements 8.1-8.4
/// </summary>
public enum PacketType : byte
{
    /// <summary>
    /// Initial handshake packet from client to server
    /// </summary>
    Hello = 0x01,

    /// <summary>
    /// Acknowledgment from server to client
    /// </summary>
    HelloAck = 0x02,

    /// <summary>
    /// Authentication request from server to client
    /// </summary>
    AuthRequest = 0x03,

    /// <summary>
    /// Authentication response from client to server
    /// </summary>
    AuthResponse = 0x04,

    /// <summary>
    /// Authentication success notification from server
    /// </summary>
    AuthSuccess = 0x05,

    /// <summary>
    /// Authentication failure notification from server
    /// </summary>
    AuthFailure = 0x06,

    /// <summary>
    /// Stream configuration from server to client
    /// </summary>
    StreamConfig = 0x07,

    /// <summary>
    /// Video frame data from server to client
    /// </summary>
    VideoFrame = 0x08,

    /// <summary>
    /// Heartbeat ping packet
    /// </summary>
    Ping = 0x09,

    /// <summary>
    /// Heartbeat pong response
    /// </summary>
    Pong = 0x0A,

    /// <summary>
    /// Statistics packet
    /// </summary>
    Stats = 0x0B,

    /// <summary>
    /// Graceful disconnect notification
    /// </summary>
    Bye = 0x0C,

    /// <summary>
    /// Media endpoint readiness from client to server. Sent only when a separate
    /// media plane (RTP/UDP) was negotiated; carries the viewer's UDP port.
    /// </summary>
    MediaReady = 0x0D,

    /// <summary>
    /// Keyframe request from client to server. Sent when the media receiver lost
    /// data and needs a fresh IDR before decoding can resume.
    /// </summary>
    KeyframeRequest = 0x0E
}
