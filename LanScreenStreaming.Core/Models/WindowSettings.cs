using System.Text.Json.Serialization;

namespace LanScreenStreaming.Core.Models;

/// <summary>
/// Application window position and size settings.
/// </summary>
public class WindowSettings
{
    /// <summary>
    /// Window left position. Default: 100.
    /// </summary>
    [JsonPropertyName("left")]
    public double Left { get; set; } = 100;

    /// <summary>
    /// Window top position. Default: 100.
    /// </summary>
    [JsonPropertyName("top")]
    public double Top { get; set; } = 100;

    /// <summary>
    /// Window width. Default: 1200.
    /// </summary>
    [JsonPropertyName("width")]
    public double Width { get; set; } = 1200;

    /// <summary>
    /// Window height. Default: 800.
    /// </summary>
    [JsonPropertyName("height")]
    public double Height { get; set; } = 800;

    /// <summary>
    /// Whether the window is maximized. Default: false.
    /// </summary>
    [JsonPropertyName("maximized")]
    public bool Maximized { get; set; } = false;
}
