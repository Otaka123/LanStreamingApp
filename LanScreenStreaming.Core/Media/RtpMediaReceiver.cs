using System.Net.Sockets;
using LanScreenStreaming.Core.Diagnostics;
using LanScreenStreaming.Core.Encoding;
using Microsoft.Extensions.Logging;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Media receiver for the RTP/UDP path. Runs a single, non-concurrent UDP receive
/// loop, feeds the <see cref="RtpReceiver"/> reassembler, and raises fully
/// reassembled access units as <see cref="EncodedFrame"/> through the
/// <see cref="IMediaReceiver"/> seam (migration design §9.6).
/// <para>
/// A periodic flush advances the reorder buffer past a stalled gap so a lost
/// packet cannot block the stream forever. When a gap or an incomplete access unit
/// is detected a keyframe is requested through <see cref="KeyframeRequested"/> so
/// the control plane can ask the presenter for a fresh IDR.
/// </para>
/// <para>
/// The <see cref="UdpClient"/> is owned by the caller; this receiver only reads
/// from it and never disposes it.
/// </para>
/// </summary>
public sealed class RtpMediaReceiver : IMediaReceiver
{
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(Rtp.DefaultFlushIntervalMs);

    private readonly UdpClient _udpClient;
    private readonly ILogger _logger;
    private readonly RtpReceiver _reassembler;
    private readonly uint? _expectedSsrc;
    private readonly StreamingMetrics? _metrics;
    private readonly CancellationTokenSource _cts = new();

    // Last-seen cumulative counters, so per-packet deltas can be pushed to the
    // metrics store without double counting.
    private long _lastLost;
    private long _lastDuplicates;
    private long _lastLate;
    private long _lastIncomplete;

    private Task? _receiveLoop;
    private IDisposable? _externalCancellation;
    private long _frameNumber;
    private long _baseLocalTicks = -1;
    private uint _baseRtpTimestamp;
    private bool _started;
    private bool _stopped;
    private bool _disposed;

    /// <inheritdoc />
    public event Action<EncodedFrame>? AccessUnitReceived;

    /// <summary>
    /// Raised when a keyframe is required before decoding can resume. The control
    /// plane should send a keyframe request and then call
    /// <see cref="ClearKeyframeNeeded"/>.
    /// </summary>
    public event Action? KeyframeRequested;

    /// <inheritdoc />
    public bool KeyframeNeeded => _reassembler.KeyframeNeeded;

    /// <summary>Reassembly statistics (loss, duplicates, incomplete access units).</summary>
    public RtpReceiverStatistics Statistics => _reassembler.Statistics;

    /// <summary>Number of packets currently held in the reorder/jitter buffer.</summary>
    public int BufferedPacketCount => _reassembler.BufferedPacketCount;

    /// <summary>
    /// Initializes a new instance of <see cref="RtpMediaReceiver"/>.
    /// </summary>
    /// <param name="udpClient">Bound UDP socket to receive RTP on (not owned by this receiver).</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="expectedSsrc">When set, packets with a different SSRC are ignored.</param>
    /// <param name="maxBufferedPackets">Reorder-buffer depth.</param>
    /// <param name="metrics">Optional metrics store for diagnostics (Section 4.10).</param>
    public RtpMediaReceiver(
        UdpClient udpClient,
        ILogger logger,
        uint? expectedSsrc = null,
        int maxBufferedPackets = Rtp.DefaultMaxBufferedPackets,
        StreamingMetrics? metrics = null)
    {
        _udpClient = udpClient ?? throw new ArgumentNullException(nameof(udpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _expectedSsrc = expectedSsrc;
        _reassembler = new RtpReceiver(maxBufferedPackets);
        _metrics = metrics;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(RtpMediaReceiver));
        }

        if (_started)
        {
            return Task.CompletedTask;
        }

        _started = true;

        if (cancellationToken.CanBeCanceled)
        {
            _externalCancellation = cancellationToken.Register(static state =>
            {
                try { ((CancellationTokenSource)state!).Cancel(); }
                catch (ObjectDisposedException) { }
            }, _cts);
        }

        _receiveLoop = Task.Run(ReceiveLoopAsync);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _cts.Cancel();

        if (_receiveLoop is not null)
        {
            try
            {
                await Task.WhenAny(_receiveLoop, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown races.
            }
        }
    }

    /// <inheritdoc />
    public void Reset()
    {
        _reassembler.Reset();
        _baseLocalTicks = -1;
        _lastLost = 0;
        _lastDuplicates = 0;
        _lastLate = 0;
        _lastIncomplete = 0;
    }

    /// <inheritdoc />
    public void ClearKeyframeNeeded() => _reassembler.ClearKeyframeNeeded();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);

        _externalCancellation?.Dispose();
        _cts.Dispose();
    }

    private async Task ReceiveLoopAsync()
    {
        var ct = _cts.Token;

        // Keep exactly one receive outstanding at a time; the flush tick is a
        // timeout that lets a stalled gap be advanced without racing the socket.
        var pending = _udpClient.ReceiveAsync(ct).AsTask();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var tick = Task.Delay(FlushInterval, ct);
                var finished = await Task.WhenAny(pending, tick).ConfigureAwait(false);

                if (finished == pending)
                {
                    var datagram = (await pending.ConfigureAwait(false)).Buffer;
                    pending = _udpClient.ReceiveAsync(ct).AsTask();
                    HandleDatagram(datagram);
                }
                else if (_reassembler.BufferedPacketCount > 0)
                {
                    // No packet arrived within the flush interval but a gap is
                    // still holding the reorder buffer back: step past it.
                    HandleCompleted(_reassembler.Flush());
                }

                if (_reassembler.KeyframeNeeded)
                {
                    KeyframeRequested?.Invoke();
                }

                // Push reassembly health deltas (loss, duplicates, incomplete AUs)
                // into the metrics store once per loop iteration.
                SyncNetworkCounters();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Socket closed underneath us; expected during shutdown.
        }
        catch (SocketException ex)
        {
            _logger.LogWarning(ex, "RTP receive failed; media receiver stopping");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RTP media receive loop failed");
        }
        finally
        {
            try { await pending.ConfigureAwait(false); }
            catch { /* observe the cancelled/disposed receive */ }
        }
    }

    private void HandleDatagram(byte[] datagram)
    {
        // Ignore datagrams from a foreign source (e.g. a stray sender).
        if (_expectedSsrc is uint expected &&
            Rtp.TryParse(datagram, out var parsed) && parsed.Valid && parsed.Ssrc != expected)
        {
            return;
        }

        HandleCompleted(_reassembler.Process(datagram));
    }

    private void HandleCompleted(IReadOnlyList<byte[]> accessUnits)
    {
        if (accessUnits.Count == 0)
        {
            return;
        }

        var rtpTimestamp = _reassembler.LastCompletedTimestamp;

        foreach (var data in accessUnits)
        {
            _metrics?.RecordAccessUnitReceived();

            AccessUnitReceived?.Invoke(new EncodedFrame
            {
                Data = data,
                IsKeyframe = ContainsIdr(data),
                FrameNumber = ++_frameNumber,
                Timestamp = MapTimestamp(rtpTimestamp)
            });
        }
    }

    /// <summary>
    /// Copies the reassembler's cumulative loss/duplicate/incomplete counters into
    /// the metrics store as deltas, so the diagnostics view reflects network health
    /// without double counting across loop iterations.
    /// </summary>
    private void SyncNetworkCounters()
    {
        if (_metrics is null)
        {
            return;
        }

        var stats = _reassembler.Statistics;

        if (stats.Lost > _lastLost)
        {
            _metrics.RecordPacketsLost(stats.Lost - _lastLost);
            _lastLost = stats.Lost;
        }

        if (stats.Duplicates > _lastDuplicates)
        {
            _metrics.RecordPacketsDuplicated(stats.Duplicates - _lastDuplicates);
            _lastDuplicates = stats.Duplicates;
        }

        // Packets that were reordered but arrived too late to be used are the only
        // reorder signal the reassembler exposes.
        if (stats.Late > _lastLate)
        {
            _metrics.RecordPacketsReordered(stats.Late - _lastLate);
            _lastLate = stats.Late;
        }

        if (stats.IncompleteAccessUnits > _lastIncomplete)
        {
            _metrics.RecordIncompleteAccessUnits(stats.IncompleteAccessUnits - _lastIncomplete);
            _lastIncomplete = stats.IncompleteAccessUnits;
        }
    }

    /// <summary>
    /// Maps an RTP 90 kHz timestamp to a monotonic capture-time estimate. RTP has
    /// no absolute epoch, so the first access unit anchors the timeline at local
    /// arrival; the result is an estimate, not a measured one-way latency.
    /// </summary>
    private long MapTimestamp(uint rtpTimestamp)
    {
        if (_baseLocalTicks < 0)
        {
            _baseLocalTicks = DateTime.UtcNow.Ticks;
            _baseRtpTimestamp = rtpTimestamp;
        }

        // Unsigned subtraction handles 32-bit RTP timestamp wraparound.
        var deltaTicks = (long)(uint)(rtpTimestamp - _baseRtpTimestamp);
        return _baseLocalTicks + deltaTicks * TimeSpan.TicksPerSecond / Rtp.ClockRate;
    }

    /// <summary>
    /// Returns true when the Annex-B access unit contains an IDR slice
    /// (NAL unit type 5). Allocation-free: it scans start codes in place.
    /// </summary>
    private static bool ContainsIdr(ReadOnlySpan<byte> annexB)
    {
        for (var i = 0; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] != 0 || annexB[i + 1] != 0)
            {
                continue;
            }

            int nalStart;
            if (annexB[i + 2] == 1)
            {
                nalStart = i + 3; // 3-byte start code
            }
            else if (annexB[i + 2] == 0 && i + 3 < annexB.Length && annexB[i + 3] == 1)
            {
                nalStart = i + 4; // 4-byte start code
            }
            else
            {
                continue;
            }

            if (nalStart < annexB.Length && (annexB[nalStart] & 0x1F) == 5)
            {
                return true;
            }
        }

        return false;
    }
}
