namespace LanScreenStreaming.Core.Decoding;

/// <summary>
/// Interface for video decoding implementations.
/// Implements Requirements 11.6-11.7
/// </summary>
public interface IVideoDecoder : IDisposable
{
    /// <summary>
    /// Gets whether hardware acceleration is being used.
    /// </summary>
    bool IsHardwareAccelerated { get; }

    /// <summary>
    /// Human-readable identity of the active decoder for diagnostics.
    /// </summary>
    string DecoderIdentity { get; }

    /// <summary>
    /// Initializes the decoder with the specified parameters.
    /// </summary>
    /// <param name="width">Video width in pixels</param>
    /// <param name="height">Video height in pixels</param>
    /// <param name="framerate">Framerate in frames per second</param>
    /// <param name="useHardware">Whether to attempt hardware acceleration</param>
    Task InitializeAsync(int width, int height, int framerate, bool useHardware);

    /// <summary>
    /// Decodes encoded video data.
    /// </summary>
    /// <param name="encodedData">Encoded H.264/H.265 data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Decoded frame, or null if decoder needs more input</returns>
    Task<DecodedFrame?> DecodeAsync(byte[] encodedData, CancellationToken cancellationToken = default);
}

/// <summary>
/// A decoded video frame ready for WPF rendering.
/// </summary>
public class DecodedFrame
{
    /// <summary>
    /// WriteableBitmap for WPF rendering.
    /// </summary>
    public object? Bitmap { get; set; }

    /// <summary>
    /// Raw BGRA pixel data (4 bytes per pixel, stride = Width * 4).
    /// Used to render directly into a reusable WriteableBitmap without extra copies.
    /// </summary>
    public byte[]? RawData { get; set; }

    /// <summary>
    /// Width of the frame in pixels
    /// </summary>
    public int Width { get; set; }

    /// <summary>
    /// Height of the frame in pixels
    /// </summary>
    public int Height { get; set; }

    /// <summary>
    /// Decode timestamp in ticks (100-nanosecond intervals)
    /// </summary>
    public long DecodeTimestamp { get; set; }

    /// <summary>
    /// Frame number
    /// </summary>
    public long FrameNumber { get; set; }
}
