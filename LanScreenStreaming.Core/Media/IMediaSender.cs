using LanScreenStreaming.Core.Encoding;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Live per-viewer statistics for a media sender (Section 4.10): how many access
/// units were sent, the current outbound queue depth, and how many whole access
/// units were dropped because the viewer fell behind.
/// </summary>
/// <param name="AccessUnitsSent">Access units handed to the viewer's sender.</param>
/// <param name="QueueDepth">Access units currently waiting in the outbound queue.</param>
/// <param name="DroppedAccessUnits">Whole access units dropped due to queue overflow.</param>
public readonly record struct MediaSenderStatistics(long AccessUnitsSent, int QueueDepth, long DroppedAccessUnits)
{
    /// <summary>An all-zero snapshot (used by transports without a queue).</summary>
    public static MediaSenderStatistics Empty => default;
}

/// <summary>
/// Sends encoded video access units to a single viewer over the negotiated
/// transport (migration design §9.3).
/// <para>
/// One instance exists per viewer, so a slow or failed viewer is isolated from
/// the others and cannot stall capture or encoding. The access unit is encoded
/// once and handed to each viewer's sender.
/// </para>
/// </summary>
public interface IMediaSender : IAsyncDisposable
{
    /// <summary>The transport this sender uses.</summary>
    TransportMode Mode { get; }

    /// <summary>
    /// Live per-viewer statistics for diagnostics. Transports without a queue
    /// (the TCP path) return <see cref="MediaSenderStatistics.Empty"/>.
    /// </summary>
    MediaSenderStatistics Statistics => MediaSenderStatistics.Empty;

    /// <summary>
    /// Sends one encoded access unit (Annex-B H.264) to this viewer.
    /// </summary>
    /// <param name="accessUnit">Encoded access unit.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task SendAccessUnitAsync(EncodedFrame accessUnit, CancellationToken cancellationToken = default);
}
