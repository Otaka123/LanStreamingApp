using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Selects the media transport used to deliver encoded access units to viewers.
/// <para>
/// <see cref="Rtp"/> is the default for LAN video (low latency, no TCP head-of-line
/// blocking). <see cref="Tcp"/> remains as a rollback that shares the control
/// connection with video.
/// </para>
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TransportMode
{
    /// <summary>Video frames share the TCP control connection (legacy path).</summary>
    Tcp = 0,

    /// <summary>Video access units are sent as RTP over UDP.</summary>
    Rtp = 1
}
