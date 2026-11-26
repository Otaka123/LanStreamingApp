using System.Diagnostics;

namespace LanScreenStreaming.Core.Diagnostics;

/// <summary>
/// Monotonic rate meter for a stream of events. Counts are updated from the hot
/// path with interlocked operations; <see cref="Sample"/> is intended to be
/// called from a single reader (e.g. a UI refresh) and returns the events per
/// second since the previous sample.
/// <para>
/// Uses <see cref="Stopwatch"/> for monotonic time so it is unaffected by system
/// clock changes (Section 4.10; Rule 17).
/// </para>
/// </summary>
public sealed class RateMeter
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _total;
    private long _lastTotal;
    private long _lastTimestamp;

    /// <summary>Total events counted so far.</summary>
    public long Total => Interlocked.Read(ref _total);

    /// <summary>Counts one event.</summary>
    public void Increment() => Interlocked.Increment(ref _total);

    /// <summary>Counts <paramref name="value"/> events (for example bytes).</summary>
    public void Add(long value) => Interlocked.Add(ref _total, value);

    /// <summary>
    /// Events per second since the previous call. Returns 0 on the first call
    /// (no elapsed window yet).
    /// </summary>
    public double Sample()
    {
        var now = _clock.ElapsedTicks;
        var total = Interlocked.Read(ref _total);
        var deltaCount = total - _lastTotal;
        var deltaTicks = now - _lastTimestamp;

        _lastTotal = total;
        _lastTimestamp = now;

        return deltaTicks <= 0 ? 0 : deltaCount * (double)Stopwatch.Frequency / deltaTicks;
    }
}

/// <summary>
/// Accumulates stage durations (in <see cref="Stopwatch"/> ticks) and reports an
/// allocation-free average (Section 4.10).
/// </summary>
public sealed class DurationMeter
{
    private long _totalTicks;
    private long _samples;

    /// <summary>Number of recorded samples.</summary>
    public long Samples => Interlocked.Read(ref _samples);

    /// <summary>Records one duration sample, in <see cref="Stopwatch"/> ticks.</summary>
    public void Record(long elapsedTicks)
    {
        Interlocked.Add(ref _totalTicks, elapsedTicks);
        Interlocked.Increment(ref _samples);
    }

    /// <summary>Average duration in milliseconds (0 when no samples).</summary>
    public double AverageMilliseconds
    {
        get
        {
            var samples = Interlocked.Read(ref _samples);
            if (samples == 0)
            {
                return 0;
            }

            var ticks = Interlocked.Read(ref _totalTicks);
            return ticks / (double)Stopwatch.Frequency * 1000.0 / samples;
        }
    }
}

/// <summary>
/// Samples process CPU usage and working-set memory for the diagnostics view.
/// CPU usage is the delta of <see cref="Process.TotalProcessorTime"/> between
/// samples, normalised by wall-clock time and the logical processor count.
/// </summary>
public sealed class ProcessUsageSampler
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastCpuTime = TimeSpan.Zero;
    private long _lastTimestamp;

    /// <summary>Working set of the current process, in bytes.</summary>
    public long WorkingSetBytes => _process.WorkingSet64;

    /// <summary>CPU usage in percent (0-100) since the previous call.</summary>
    public double SampleCpuPercent()
    {
        var now = _clock.ElapsedTicks;
        var cpu = _process.TotalProcessorTime;
        var cpuDelta = cpu - _lastCpuTime;
        var tickDelta = now - _lastTimestamp;

        _lastCpuTime = cpu;
        _lastTimestamp = now;

        if (tickDelta <= 0)
        {
            return 0;
        }

        var elapsedSeconds = tickDelta / (double)Stopwatch.Frequency;
        var cpuSeconds = cpuDelta.TotalSeconds;
        var percent = cpuSeconds / (elapsedSeconds * Environment.ProcessorCount) * 100.0;
        return Math.Clamp(percent, 0, 100);
    }
}

/// <summary>
/// Thread-safe, allocation-free metrics store for the streaming pipeline
/// (Section 4.10). Individual stages record counters and durations from the hot
/// path; the UI samples rates once per refresh. All durations use
/// <see cref="Stopwatch"/> (Rule 17), and the cross-machine latency figure is an
/// estimate, not a measured one-way value.
/// </summary>
public sealed class StreamingMetrics
{
    // ----- Broadcast pipeline ---------------------------------------------

    /// <summary>Raw frames produced by the capturer ("capture FPS").</summary>
    public RateMeter CaptureFps { get; } = new();

    /// <summary>Frames that entered the processing stage ("processing FPS").</summary>
    public RateMeter ProcessingFps { get; } = new();

    /// <summary>Processing (frame-preparation) duration.</summary>
    public DurationMeter ProcessingDuration { get; } = new();

    /// <summary>Frames produced by the encoder ("encode FPS").</summary>
    public RateMeter EncodeFps { get; } = new();

    /// <summary>Encode duration.</summary>
    public DurationMeter EncodeDuration { get; } = new();

    /// <summary>Encoded bytes per second (the encoded bitrate).</summary>
    public RateMeter EncodedBytesPerSecond { get; } = new();

    /// <summary>Access units handed to the per-viewer senders ("distribution FPS").</summary>
    public RateMeter DistributionFps { get; } = new();

    // ----- Receive pipeline -----------------------------------------------

    /// <summary>Access units reassembled from the media plane ("receive FPS").</summary>
    public RateMeter ReceiveFps { get; } = new();

    /// <summary>Frames decoded by the decoder ("decode FPS").</summary>
    public RateMeter DecodeFps { get; } = new();

    /// <summary>Decode duration.</summary>
    public DurationMeter DecodeDuration { get; } = new();

    /// <summary>Frames rendered to the view ("display FPS").</summary>
    public RateMeter DisplayFps { get; } = new();

    /// <summary>
    /// Control-plane round-trip time measured from ping/pong pairs on the
    /// broadcaster (same-machine clock, so it is a true RTT — audit E1).
    /// </summary>
    public DurationMeter RoundTripTime { get; } = new();

    /// <summary>
    /// Local receive-side pipeline time: access-unit arrival to pixels on screen.
    /// This is the viewer's glass-to-glass lower bound; it excludes network and
    /// encode time (audit E1).
    /// </summary>
    public DurationMeter PipelineLatency { get; } = new();

    // ----- Encoder identity / mode ----------------------------------------

    /// <summary>Human-readable encoder identity (for example the MFT name).</summary>
    public string EncoderIdentity { get; set; } = "unknown";

    /// <summary>Whether the encoder is running on hardware.</summary>
    public bool EncoderHardware { get; set; }

    // ----- Raw counters ----------------------------------------------------

    private long _droppedRawFrames;
    private long _senderDrops;
    private long _incompleteAccessUnits;
    private long _packetsLost;
    private long _packetsReordered;
    private long _packetsDuplicated;
    private long _transportErrors;
    private long _reconnects;
    private long _jitterBits;

    /// <summary>Raw frames dropped because the previous frame was still in flight.</summary>
    public long DroppedRawFrames => Interlocked.Read(ref _droppedRawFrames);

    /// <summary>Access units dropped by the per-viewer senders (queue overflow).</summary>
    public long SenderDroppedAccessUnits => Interlocked.Read(ref _senderDrops);

    /// <summary>Encoded access units discarded because reassembly could not complete.</summary>
    public long IncompleteAccessUnits => Interlocked.Read(ref _incompleteAccessUnits);

    /// <summary>RTP packets counted as lost.</summary>
    public long PacketsLost => Interlocked.Read(ref _packetsLost);

    /// <summary>RTP packets that arrived out of order and were reordered.</summary>
    public long PacketsReordered => Interlocked.Read(ref _packetsReordered);

    /// <summary>RTP packets that arrived more than once.</summary>
    public long PacketsDuplicated => Interlocked.Read(ref _packetsDuplicated);

    /// <summary>Transport errors observed on the media or control plane.</summary>
    public long TransportErrors => Interlocked.Read(ref _transportErrors);

    /// <summary>Automatic reconnection attempts that succeeded.</summary>
    public long Reconnects => Interlocked.Read(ref _reconnects);

    /// <summary>
    /// RFC 3550 interarrival jitter of the media stream, in milliseconds.
    /// Updated per completed access unit on the RTP receive path (audit E1).
    /// </summary>
    public double JitterMilliseconds =>
        BitConverter.Int64BitsToDouble(Interlocked.Read(ref _jitterBits));

    /// <summary>Gen-0 collections since process start (sampled on UI refresh).</summary>
    public int Gen0Collections => GC.CollectionCount(0);

    /// <summary>Gen-1 collections since process start.</summary>
    public int Gen1Collections => GC.CollectionCount(1);

    /// <summary>Gen-2 collections since process start.</summary>
    public int Gen2Collections => GC.CollectionCount(2);

    /// <summary>Samples process CPU and memory for the diagnostics display.</summary>
    public ProcessUsageSampler Process { get; } = new();

    // ----- Broadcast pipeline methods -------------------------------------

    /// <summary>Records a raw captured frame.</summary>
    public void RecordCaptured() => CaptureFps.Increment();

    /// <summary>Records a raw frame dropped before processing.</summary>
    public void RecordDroppedRawFrame() => Interlocked.Increment(ref _droppedRawFrames);

    /// <summary>Records one processed frame and how long processing took.</summary>
    public void RecordProcessing(long elapsedTicks)
    {
        ProcessingFps.Increment();
        ProcessingDuration.Record(elapsedTicks);
    }

    /// <summary>Records one encoded frame, its size and how long encoding took.</summary>
    public void RecordEncoded(int bytes, long elapsedTicks)
    {
        EncodeFps.Increment();
        EncodeDuration.Record(elapsedTicks);
        EncodedBytesPerSecond.Add(bytes);
    }

    /// <summary>Records one access unit handed to the senders (per viewer).</summary>
    public void RecordDistribution() => DistributionFps.Increment();

    /// <summary>Records a whole access unit dropped by a per-viewer sender.</summary>
    public void RecordSenderDrop() => Interlocked.Increment(ref _senderDrops);

    // ----- Receive pipeline methods ---------------------------------------

    /// <summary>Records one reassembled access unit.</summary>
    public void RecordAccessUnitReceived() => ReceiveFps.Increment();

    /// <summary>Records one decoded frame and how long decoding took.</summary>
    public void RecordDecoded(long elapsedTicks)
    {
        DecodeFps.Increment();
        DecodeDuration.Record(elapsedTicks);
    }

    /// <summary>Records one frame rendered to the view.</summary>
    public void RecordDisplayed() => DisplayFps.Increment();

    // ----- Network health methods -----------------------------------------

    /// <summary>Adds to the incomplete-access-unit counter.</summary>
    public void RecordIncompleteAccessUnits(long count)
    {
        if (count > 0) Interlocked.Add(ref _incompleteAccessUnits, count);
    }

    /// <summary>Adds to the lost-packet counter.</summary>
    public void RecordPacketsLost(long count)
    {
        if (count > 0) Interlocked.Add(ref _packetsLost, count);
    }

    /// <summary>Adds to the reordered-packet counter.</summary>
    public void RecordPacketsReordered(long count)
    {
        if (count > 0) Interlocked.Add(ref _packetsReordered, count);
    }

    /// <summary>Adds to the duplicated-packet counter.</summary>
    public void RecordPacketsDuplicated(long count)
    {
        if (count > 0) Interlocked.Add(ref _packetsDuplicated, count);
    }

    /// <summary>Records one transport error.</summary>
    public void RecordTransportError() => Interlocked.Increment(ref _transportErrors);

    /// <summary>Records one successful automatic reconnection.</summary>
    public void RecordReconnect() => Interlocked.Increment(ref _reconnects);

    /// <summary>Records one ping/pong round-trip time, in <see cref="Stopwatch"/> ticks.</summary>
    public void RecordRoundTripTime(long elapsedTicks) => RoundTripTime.Record(elapsedTicks);

    /// <summary>Records the local receive pipeline latency, in <see cref="Stopwatch"/> ticks.</summary>
    public void RecordPipelineLatency(long elapsedTicks) => PipelineLatency.Record(elapsedTicks);

    /// <summary>Publishes the latest RFC 3550 interarrival jitter estimate, in ms.</summary>
    public void RecordJitter(double jitterMilliseconds) =>
        Interlocked.Exchange(ref _jitterBits, BitConverter.DoubleToInt64Bits(jitterMilliseconds));

    /// <summary>
    /// Resets every rate, duration and counter (for example when a new session
    /// begins) so stale values from a previous run are not displayed.
    /// </summary>
    public void Reset()
    {
        Interlocked.Exchange(ref _droppedRawFrames, 0);
        Interlocked.Exchange(ref _senderDrops, 0);
        Interlocked.Exchange(ref _incompleteAccessUnits, 0);
        Interlocked.Exchange(ref _packetsLost, 0);
        Interlocked.Exchange(ref _packetsReordered, 0);
        Interlocked.Exchange(ref _packetsDuplicated, 0);
        Interlocked.Exchange(ref _transportErrors, 0);
        Interlocked.Exchange(ref _reconnects, 0);
        EncoderIdentity = "unknown";
        EncoderHardware = false;
    }
}
