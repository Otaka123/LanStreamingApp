using LanScreenStreaming.Core.Encoding;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Receives encoded video access units from a presenter over the negotiated
/// transport (migration design §9.3).
/// <para>
/// Implementations reassemble complete access units and raise
/// <see cref="AccessUnitReceived"/>; incomplete or lost data is dropped and
/// surfaced through <see cref="KeyframeNeeded"/> so the control plane can request
/// a fresh IDR (design §9.6).
/// </para>
/// </summary>
public interface IMediaReceiver : IAsyncDisposable
{
    /// <summary>Raised for each fully reassembled access unit, in order.</summary>
    event Action<EncodedFrame>? AccessUnitReceived;

    /// <summary>
    /// True when data was lost and a new keyframe is required before decoding can
    /// resume.
    /// </summary>
    bool KeyframeNeeded { get; }

    /// <summary>Starts receiving media.</summary>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>Stops receiving media.</summary>
    Task StopAsync();

    /// <summary>Clears buffers and reassembly state (e.g. on reconnect).</summary>
    void Reset();

    /// <summary>Clears <see cref="KeyframeNeeded"/> after recovery was requested.</summary>
    void ClearKeyframeNeeded();
}
