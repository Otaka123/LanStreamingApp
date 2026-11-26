using System.Buffers;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Counters exposed by <see cref="RtpReceiver"/> for diagnostics (Section 4.10).
/// Updated on the receive path; read from a metrics/UI context.
/// </summary>
public sealed class RtpReceiverStatistics
{
    public long Received { get; internal set; }
    public long Lost { get; internal set; }
    public long Duplicates { get; internal set; }
    public long Late { get; internal set; }
    public long Malformed { get; internal set; }
    public long Ignored { get; internal set; }
    public long CompletedAccessUnits { get; internal set; }
    public long IncompleteAccessUnits { get; internal set; }
}

/// <summary>
/// Receives RTP/H.264 packets (RFC 6184 mode 1: single-NAL + FU-A, plus STAP-A
/// parsing) and reassembles complete access units in Annex-B form, so the result
/// can be fed straight into the existing H.264 decoder.
/// <para>
/// A bounded jitter/reorder buffer handles out-of-order arrival; duplicates and
/// late packets are dropped and counted; gaps are counted as loss. When a gap
/// forces the receiver past missing data, the affected access unit is discarded
/// and <see cref="KeyframeNeeded"/> is raised so the caller can request a fresh IDR.
/// </para>
/// </summary>
public sealed class RtpReceiver
{
    private readonly struct PendingPacket
    {
        public PendingPacket(byte[] buffer, int length, bool marker, uint timestamp)
        {
            Buffer = buffer;
            Length = length;
            Marker = marker;
            Timestamp = timestamp;
        }

        /// <summary>Rented payload buffer; only the first <see cref="Length"/> bytes are valid.</summary>
        public byte[] Buffer { get; }
        public int Length { get; }
        public bool Marker { get; }
        public uint Timestamp { get; }
    }

    private readonly int _maxBufferedPackets;
    private readonly int _duplicateWindowSize;

    /// <summary>
    /// Maximum forward jump accepted for a packet's sequence number. A packet
    /// further ahead than this is treated as spoofed/corrupt and ignored instead
    /// of dragging <c>_nextExpected</c> forward and poisoning the loss counters
    /// (audit M2). Sized well above any legitimate reorder/loss burst.
    /// </summary>
    private const long MaxForwardSequenceJump = 1024;
    private readonly SortedDictionary<long, PendingPacket> _pending = new();
    private readonly HashSet<long> _recentlyConsumed = new();
    private readonly RtpReceiverStatistics _statistics = new();

    private long _nextExpected = -1;
    private MemoryStream? _currentAccessUnit;
    private uint _currentTimestamp;
    private bool _hasTimestamp;
    private bool _fuInProgress;

    /// <summary>Set when data was lost and a new keyframe is required to recover.</summary>
    public bool KeyframeNeeded { get; private set; }

    /// <summary>
    /// RTP timestamp of the most recently completed access unit. Valid whenever
    /// <see cref="Process"/> or <see cref="Flush"/> returns one or more access units.
    /// </summary>
    public uint LastCompletedTimestamp { get; private set; }

    /// <summary>Packet-loss / reorder counters.</summary>
    public RtpReceiverStatistics Statistics => _statistics;

    /// <summary>Current number of packets held in the reorder buffer.</summary>
    public int BufferedPacketCount => _pending.Count;

    public RtpReceiver(int maxBufferedPackets = Rtp.DefaultMaxBufferedPackets)
    {
        if (maxBufferedPackets < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferedPackets));
        }

        _maxBufferedPackets = maxBufferedPackets;
        // Duplicates of already-consumed packets are recognised within a window
        // sized to the reorder buffer (with a sane floor), so a retransmitted
        // packet is counted as a duplicate rather than as a stale/late arrival.
        _duplicateWindowSize = Math.Max(maxBufferedPackets, 64);
    }

    /// <summary>Clears the reorder buffer and access-unit assembly state.</summary>
    public void Reset()
    {
        // Return every rented packet payload to the pool before dropping them.
        foreach (var pending in _pending.Values)
        {
            ArrayPool<byte>.Shared.Return(pending.Buffer);
        }

        _pending.Clear();
        _nextExpected = -1;
        _currentAccessUnit = null;
        _fuInProgress = false;
        _hasTimestamp = false;
        _recentlyConsumed.Clear();
    }

    /// <summary>Clears the keyframe-needed flag after a recovery request was handled.</summary>
    public void ClearKeyframeNeeded() => KeyframeNeeded = false;

    /// <summary>
    /// Processes one received RTP packet and returns any access units that became
    /// complete and are ready to decode (in order).
    /// </summary>
    public IReadOnlyList<byte[]> Process(ReadOnlySpan<byte> rtpPacket)
    {
        var completed = new List<byte[]>();

        if (!Rtp.TryParse(rtpPacket, out var header) || header.PayloadLength <= 0)
        {
            _statistics.Malformed++;
            return completed;
        }

        _statistics.Received++;

        var extended = Extend(header.SequenceNumber);

        if (_nextExpected < 0)
        {
            // First packet seen: start tracking from it.
            _nextExpected = extended;
        }

        if (extended < _nextExpected)
        {
            // Already consumed: a retransmission inside the recent window is a
            // duplicate; anything older than the window is simply late.
            if (_recentlyConsumed.Contains(extended))
            {
                _statistics.Duplicates++;
            }
            else
            {
                _statistics.Late++;
            }

            return completed;
        }

        if (_pending.ContainsKey(extended))
        {
            _statistics.Duplicates++;
            return completed;
        }

        // A packet implausibly far ahead of the expected sequence is almost
        // certainly spoofed or the result of a massive loss burst. Dragging
        // _nextExpected forward would poison the loss counters and stall the
        // stream, so resync instead: drop receiver state and let the next
        // packet establish a fresh baseline (audit M2).
        if (extended - _nextExpected > MaxForwardSequenceJump)
        {
            _statistics.Ignored++;
            Reset();
            KeyframeNeeded = true;
            return completed;
        }

        // Rent the payload instead of allocating per packet: at hundreds of
        // packets per second per viewer this removes steady gen-0 pressure
        // (audit H3). The buffer is returned once the packet is consumed.
        var rented = ArrayPool<byte>.Shared.Rent(header.PayloadLength);
        rtpPacket.Slice(header.PayloadOffset, header.PayloadLength).CopyTo(rented);
        _pending[extended] = new PendingPacket(rented, header.PayloadLength, header.Marker, header.Timestamp);

        Drain(completed);
        return completed;
    }

    /// <summary>
    /// Forces the reorder buffer to advance past a stalled gap (e.g. on a receive
    /// timeout). Discards the in-progress access unit and raises
    /// <see cref="KeyframeNeeded"/>.
    /// </summary>
    public IReadOnlyList<byte[]> Flush()
    {
        var completed = new List<byte[]>();

        if (_pending.Count == 0)
        {
            return completed;
        }

        var target = _pending.Keys.First();
        if (target > _nextExpected)
        {
            _statistics.Lost += target - _nextExpected;
            _nextExpected = target;
            ForceKeyframe();
        }

        Drain(completed);
        return completed;
    }

    private void Drain(List<byte[]> completed)
    {
        while (true)
        {
            if (_pending.TryGetValue(_nextExpected, out var packet))
            {
                _pending.Remove(_nextExpected);
                RememberConsumed(_nextExpected);
                _nextExpected++;
                ConsumePacket(packet, completed);
                ArrayPool<byte>.Shared.Return(packet.Buffer);
                continue;
            }

            // Over capacity: the missing packet is not coming. Step past it, count
            // the loss, and force a keyframe so the decoder can recover.
            if (_pending.Count > _maxBufferedPackets)
            {
                var target = _pending.Keys.First();
                _statistics.Lost += target - _nextExpected;
                _nextExpected = target;
                ForceKeyframe();
                continue;
            }

            break;
        }
    }

    private void ConsumePacket(PendingPacket packet, List<byte[]> completed)
    {
        // A timestamp change before the marker arrived means the AU's final packet
        // was lost: the in-progress access unit is unusable.
        if (_hasTimestamp && packet.Timestamp != _currentTimestamp && (_currentAccessUnit is { Length: > 0 } || _fuInProgress))
        {
            _statistics.IncompleteAccessUnits++;
            _currentAccessUnit = null;
            _fuInProgress = false;
            KeyframeNeeded = true;
        }

        _currentTimestamp = packet.Timestamp;
        _hasTimestamp = true;

        ParseAndAppend(packet.Buffer.AsSpan(0, packet.Length));

        if (packet.Marker)
        {
            CompleteAccessUnit(completed);
        }
    }

    private void ParseAndAppend(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0)
        {
            _statistics.Malformed++;
            return;
        }

        var nalType = (byte)(payload[0] & 0x1F);

        if (nalType == Rtp.FuAType)
        {
            ConsumeFuA(payload);
        }
        else if (nalType == Rtp.StapAType)
        {
            ConsumeStapA(payload);
        }
        else
        {
            AppendNal(payload);
        }
    }

    private void ConsumeFuA(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2)
        {
            _statistics.Malformed++;
            _fuInProgress = false;
            return;
        }

        var fuHeader = payload[1];
        var start = (fuHeader & 0x80) != 0;
        var end = (fuHeader & 0x40) != 0;
        var originalType = (byte)(fuHeader & 0x1F);

        if (start)
        {
            var reconstructedHeader = (byte)((payload[0] & 0xE0) | originalType);
            EnsureAccessUnit();
            AppendBytes(Rtp.StartCode);
            _currentAccessUnit!.WriteByte(reconstructedHeader);
            _fuInProgress = true;
        }
        else if (!_fuInProgress)
        {
            // Continuation without a start fragment: unusable.
            _statistics.Malformed++;
            return;
        }

        AppendBytes(payload.Slice(2));

        if (end)
        {
            _fuInProgress = false;
        }
    }

    private void ConsumeStapA(ReadOnlySpan<byte> payload)
    {
        // Sub-NALs are length-prefixed (2 bytes, big-endian) NAL units.
        var offset = 1;
        while (offset + 2 <= payload.Length)
        {
            var nalLength = (payload[offset] << 8) | payload[offset + 1];
            offset += 2;
            if (nalLength == 0 || offset + nalLength > payload.Length)
            {
                _statistics.Malformed++;
                return;
            }

            AppendNal(payload.Slice(offset, nalLength));
            offset += nalLength;
        }
    }

    private void AppendNal(ReadOnlySpan<byte> nal)
    {
        EnsureAccessUnit();
        AppendBytes(Rtp.StartCode);
        AppendBytes(nal);
    }

    private void EnsureAccessUnit()
    {
        _currentAccessUnit ??= new MemoryStream();
    }

    private void AppendBytes(ReadOnlySpan<byte> data)
    {
        EnsureAccessUnit();
        _currentAccessUnit!.Write(data);
    }

    private void CompleteAccessUnit(List<byte[]> completed)
    {
        if (_currentAccessUnit is { Length: > 0 })
        {
            completed.Add(_currentAccessUnit.ToArray());
            _statistics.CompletedAccessUnits++;
            LastCompletedTimestamp = _currentTimestamp;
        }

        _currentAccessUnit = null;
        _fuInProgress = false;
    }

    private void ForceKeyframe()
    {
        if (_currentAccessUnit is { Length: > 0 })
        {
            _statistics.IncompleteAccessUnits++;
        }

        _currentAccessUnit = null;
        _fuInProgress = false;
        KeyframeNeeded = true;
    }

    /// <summary>
    /// Records a consumed sequence number so a later retransmission can be
    /// recognised as a duplicate, pruning entries that fell out of the window.
    /// </summary>
    private void RememberConsumed(long sequence)
    {
        _recentlyConsumed.Add(sequence);

        var cutoff = sequence - _duplicateWindowSize;
        if (cutoff >= 0)
        {
            _recentlyConsumed.RemoveWhere(s => s <= cutoff);
        }
    }

    /// <summary>
    /// Maps a 16-bit RTP sequence number onto a monotonic value that tracks
    /// wraparound relative to the current expected sequence.
    /// </summary>
    private long Extend(ushort sequenceNumber)
    {
        if (_nextExpected < 0)
        {
            return sequenceNumber;
        }

        var baseValue = _nextExpected & ~0xFFFFL;
        var candidate = baseValue | sequenceNumber;

        if (candidate - _nextExpected > 32768)
        {
            candidate -= 65536;
        }
        else if (_nextExpected - candidate > 32768)
        {
            candidate += 65536;
        }

        return candidate;
    }
}
