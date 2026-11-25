using System.Collections.Generic;
using System.Text.Json.Serialization;
using LanScreenStreaming.Core.Media;

namespace LanScreenStreaming.Core.Models;

/// <summary>
/// Broadcast mode configuration settings.
/// </summary>
public class BroadcastSettings
{
    /// <summary>
    /// Network interface ID to bind the broadcast server to.
    /// </summary>
    [JsonPropertyName("networkInterfaceId")]
    public string? NetworkInterfaceId { get; set; }

    /// <summary>
    /// TCP port for broadcasting. Default: 9876.
    /// </summary>
    [JsonPropertyName("port")]
    public int Port { get; set; } = 9876;

    /// <summary>
    /// Device name of the monitor to capture.
    /// </summary>
    [JsonPropertyName("monitorDeviceName")]
    public string? MonitorDeviceName { get; set; }

    /// <summary>
    /// Video encoding configuration.
    /// </summary>
    [JsonPropertyName("encoding")]
    public EncodingSettings Encoding { get; set; } = new();

    /// <summary>
    /// PIN for authentication. Null or empty means no PIN required.
    /// </summary>
    [JsonPropertyName("pin")]
    public string? Pin { get; set; }

    /// <summary>
    /// Whether PIN authentication is required. Default: false.
    /// </summary>
    [JsonPropertyName("requirePin")]
    public bool RequirePin { get; set; } = false;

    /// <summary>
    /// Maximum number of concurrent client connections. Default: 5 (LAN classroom size).
    /// </summary>
    [JsonPropertyName("maxClients")]
    public int MaxClients { get; set; } = 5;

    /// <summary>
    /// Media transport used to deliver video to viewers. Default: RTP/UDP for LAN.
    /// </summary>
    [JsonPropertyName("transport")]
    public TransportMode Transport { get; set; } = TransportMode.Rtp;

    /// <summary>
    /// Named quality recipe applied at broadcast start. Default: Balanced.
    /// </summary>
    [JsonPropertyName("qualityPreset")]
    public StreamingQualityPreset QualityPreset { get; set; } = StreamingQualityPreset.Balanced;

    /// <summary>
    /// List of blocked IP addresses.
    /// </summary>
    [JsonPropertyName("blockedIpAddresses")]
    public List<string> BlockedIpAddresses { get; set; } = new();
}
