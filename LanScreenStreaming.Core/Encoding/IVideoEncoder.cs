using LanScreenStreaming.Core.Capture;

namespace LanScreenStreaming.Core.Encoding;

/// <summary>
/// Interface for video encoding implementations.
/// Implements Requirements 5.5-5.6
/// </summary>
public interface IVideoEncoder : IDisposable
{
    /// <summary>
    /// Gets whether hardware acceleration is being used.
    /// </summary>
    bool IsHardwareAccelerated { get; }

    /// <summary>
    /// Gets a human-readable identity of the encoder for diagnostics (Section
    /// 4.10), for example the underlying transform name. Set after initialization.
    /// </summary>
    string EncoderIdentity { get; }

    /// <summary>
    /// Initializes the encoder with the specified parameters.
    /// </summary>
    /// <param name="width">Video width in pixels</param>
    /// <param name="height">Video height in pixels</param>
    /// <param name="framerate">Target framerate in frames per second</param>
    /// <param name="bitrate">Target bitrate in bits per second</param>
    /// <param name="useHardware">Whether to attempt hardware acceleration</param>
    Task InitializeAsync(int width, int height, int framerate, long bitrate, bool useHardware);

    /// <summary>
    /// Encodes a captured frame.
    /// </summary>
    /// <param name="frame">Captured frame to encode</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Encoded frame, or null if encoder needs more input</returns>
    Task<EncodedFrame?> EncodeAsync(CapturedFrame frame, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests that the next encoded frame be a keyframe (IDR). Used so a client
    /// that joins mid-stream can start decoding immediately.
    /// </summary>
    void RequestKeyframe();

    /// <summary>
    /// Updates sample duration and keyframe cadence without recreating the MFT.
    /// Used when a weak presenter sheds FPS after the stream is already running.
    /// </summary>
    void SetTargetFps(int framerate);
}

/// <summary>
/// An encoded video frame.
/// </summary>
public class EncodedFrame
{
    /// <summary>
    /// Encoded data (H.264/H.265 NAL units)
    /// </summary>
    public byte[] Data { get; set; } = Array.Empty<byte>();

    /// <summary>
    /// Whether this frame is a keyframe (I-frame)
    /// </summary>
    public bool IsKeyframe { get; set; }

    /// <summary>
    /// Timestamp in ticks (100-nanosecond intervals)
    /// </summary>
    public long Timestamp { get; set; }

    /// <summary>
    /// Frame number
    /// </summary>
    public long FrameNumber { get; set; }

    /// <summary>
    /// Size of encoded data in bytes
    /// </summary>
    public long Size => Data.Length;
}
