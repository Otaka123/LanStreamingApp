using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Models;

/// <summary>
/// Represents the operating mode of the application.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ApplicationMode
{
    /// <summary>
    /// Broadcast mode (server) - captures and streams screen content.
    /// </summary>
    Broadcast,

    /// <summary>
    /// Receive mode (client) - connects to a broadcaster and displays streamed content.
    /// </summary>
    Receive
}
