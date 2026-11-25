namespace LanScreenStreaming.Core.Models;

/// <summary>
/// Fixed quality recipes for LAN screen sharing. Bandwidth is plentiful on a
/// wired LAN; these presets trade CPU/GPU load for smoothness on weak machines.
/// </summary>
public enum StreamingQualityPreset
{
    Smooth = 0,
    Balanced = 1,
    Quality = 2
}

/// <summary>
/// Concrete encode parameters for a <see cref="StreamingQualityPreset"/>.
/// </summary>
public readonly record struct StreamingQualityProfile(
    StreamingQualityPreset Preset,
    string DisplayName,
    int Width,
    int Height,
    int Framerate,
    int BitrateBps)
{
    public static readonly StreamingQualityProfile Smooth = new(
        StreamingQualityPreset.Smooth,
        "Smooth — weak PC (960×540 @ 15)",
        960, 540, 15, 2_500_000);

    public static readonly StreamingQualityProfile Balanced = new(
        StreamingQualityPreset.Balanced,
        "Balanced (1280×720 @ 24)",
        1280, 720, 24, 5_000_000);

    public static readonly StreamingQualityProfile Quality = new(
        StreamingQualityPreset.Quality,
        "Quality (1920×1080 @ 30)",
        1920, 1080, 30, 8_000_000);

    public static StreamingQualityProfile For(StreamingQualityPreset preset) => preset switch
    {
        StreamingQualityPreset.Smooth => Smooth,
        StreamingQualityPreset.Quality => Quality,
        _ => Balanced
    };
}
