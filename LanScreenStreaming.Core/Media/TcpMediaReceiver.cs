using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Protocol;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Media receiver for the legacy TCP path. Video frames arrive on the same
/// connection as control traffic, so this adapter only converts an already-parsed
/// <see cref="VideoFramePacket"/> into an <see cref="EncodedFrame"/> and raises it
/// through the <see cref="IMediaReceiver"/> seam.
/// </summary>
public sealed class TcpMediaReceiver : IMediaReceiver
{
    /// <inheritdoc />
    public event Action<EncodedFrame>? AccessUnitReceived;

    /// <inheritdoc />
    public bool KeyframeNeeded => false;

    /// <summary>
    /// Called by the TCP receive loop when a video-frame packet has been parsed.
    /// </summary>
    public void OnVideoFramePacket(VideoFramePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        AccessUnitReceived?.Invoke(new EncodedFrame
        {
            Data = packet.Data,
            IsKeyframe = packet.IsKeyframe,
            Timestamp = packet.CaptureTimestamp,
            FrameNumber = packet.FrameNumber
        });
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public void Reset()
    {
    }

    /// <inheritdoc />
    public void ClearKeyframeNeeded()
    {
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
