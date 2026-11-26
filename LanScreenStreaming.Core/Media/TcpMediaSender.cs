using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Protocol;
using LanScreenStreaming.Core.Session;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Media sender for the legacy TCP path. Wraps the per-session byte queue so the
/// existing <c>SerializeVideoFrame</c> + <c>ClientSession</c> pipeline is exposed
/// through the same <see cref="IMediaSender"/> seam as the RTP sender.
/// </summary>
internal sealed class TcpMediaSender : IMediaSender
{
    private readonly ClientSession _session;

    public TcpMediaSender(ClientSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <inheritdoc />
    public TransportMode Mode => TransportMode.Tcp;

    /// <inheritdoc />
    public Task SendAccessUnitAsync(EncodedFrame accessUnit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accessUnit);

        var packet = new VideoFramePacket
        {
            Data = accessUnit.Data,
            IsKeyframe = accessUnit.IsKeyframe,
            FrameNumber = accessUnit.FrameNumber,
            CaptureTimestamp = accessUnit.Timestamp
        };

        var bytes = PacketSerializer.SerializeVideoFrame(packet, _session.PacketSequence);
        return _session.EnqueueFrameAsync(bytes, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
