namespace LanScreenStreaming.Core.Capture;

/// <summary>
/// Interface for screen capture implementations.
/// Implements Requirements 4.1-4.3
/// </summary>
public interface IScreenCapturer : IDisposable
{
    /// <summary>
    /// Event raised when a frame is captured.
    /// </summary>
    event Action<CapturedFrame>? FrameCaptured;

    /// <summary>
    /// Enumerates available monitors on the system.
    /// </summary>
    /// <returns>List of monitor information</returns>
    Task<List<MonitorInfo>> EnumerateMonitorsAsync();

    /// <summary>
    /// Initializes the capturer for a specific monitor.
    /// </summary>
    /// <param name="monitor">Monitor to capture</param>
    /// <param name="targetFps">Target frames per second</param>
    /// <param name="outputWidth">Width of the produced frames (the stream resolution)</param>
    /// <param name="outputHeight">Height of the produced frames (the stream resolution)</param>
    Task InitializeAsync(MonitorInfo monitor, int targetFps, int outputWidth, int outputHeight);

    /// <summary>
    /// Starts capturing frames.
    /// </summary>
    Task StartCaptureAsync();

    /// <summary>
    /// Stops capturing frames.
    /// </summary>
    Task StopCaptureAsync();

    /// <summary>
    /// Changes the capture cadence without restarting. Used to shed load on a
    /// weak presenter without renegotiating the stream with viewers.
    /// </summary>
    void SetTargetFps(int targetFps);
}

/// <summary>
/// Information about a monitor/display.
/// </summary>
public class MonitorInfo
{
    /// <summary>
    /// Device name (e.g., "\\\\.\\DISPLAY1")
    /// </summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>
    /// Display name (e.g., "Dell U2719D")
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Width in pixels
    /// </summary>
    public int Width { get; set; }

    /// <summary>
    /// Height in pixels
    /// </summary>
    public int Height { get; set; }

    /// <summary>
    /// Refresh rate in Hz
    /// </summary>
    public int RefreshRate { get; set; }

    /// <summary>
    /// Whether this is the primary monitor
    /// </summary>
    public bool IsPrimary { get; set; }

    /// <summary>
    /// Left coordinate in virtual screen space
    /// </summary>
    public int Left { get; set; }

    /// <summary>
    /// Top coordinate in virtual screen space
    /// </summary>
    public int Top { get; set; }
}

/// <summary>
/// A captured frame from the screen.
/// </summary>
public class CapturedFrame
{
    /// <summary>
    /// Bitmap representation of the frame (for simpler encoding)
    /// </summary>
    public object? Bitmap { get; set; }

    /// <summary>
    /// Width of the frame in pixels
    /// </summary>
    public int Width { get; set; }

    /// <summary>
    /// Height of the frame in pixels
    /// </summary>
    public int Height { get; set; }

    /// <summary>
    /// Capture timestamp in ticks (100-nanosecond intervals)
    /// </summary>
    public long CaptureTimestamp { get; set; }

    /// <summary>
    /// Frame number
    /// </summary>
    public long FrameNumber { get; set; }

    /// <summary>
    /// Returns a pooled capture bitmap to the capturer. Must be called exactly
    /// once when the consumer is finished with <see cref="Bitmap"/>.
    /// </summary>
    public Action? ReturnToPool { get; set; }
}
