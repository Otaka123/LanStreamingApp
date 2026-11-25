namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Collapses a burst of keyframe requests into one IDR. Five viewers on a LAN
/// can all ask for a keyframe after the same loss event; emitting an IDR for
/// each request stalls weak presenters and spikes bitrate.
/// </summary>
public sealed class KeyframeRequestGate
{
    public const int DefaultMinIntervalMs = 400;

    private readonly int _minIntervalMs;
    private long _lastGrantedMs;

    public KeyframeRequestGate(int minIntervalMs = DefaultMinIntervalMs)
    {
        _minIntervalMs = minIntervalMs < 0 ? 0 : minIntervalMs;
    }

    /// <summary>
    /// Returns true once; subsequent calls within the interval return false.
    /// Thread-safe.
    /// </summary>
    public bool TryAcquire()
    {
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref _lastGrantedMs);
        if (now - previous < _minIntervalMs)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _lastGrantedMs, now, previous) == previous;
    }
}
