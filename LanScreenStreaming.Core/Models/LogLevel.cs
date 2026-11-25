using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Models;

/// <summary>
/// Represents logging severity levels.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LogLevel
{
    Verbose,
    Debug,
    Information,
    Warning,
    Error,
    Fatal
}
