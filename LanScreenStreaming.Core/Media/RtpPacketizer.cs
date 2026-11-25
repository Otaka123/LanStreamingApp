namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Packetizes H.264 access units (Annex-B, as produced by
/// <see cref="LanScreenStreaming.Core.Encoding.MediaFoundationEncoder"/>) into RTP
/// packets per RFC 6184, non-interleaved packetization mode (mode 1):
/// single-NAL for small NAL units and FU-A for large ones.
/// <para>
/// One instance owns one media stream: it holds the SSRC and the 16-bit sequence
/// counter (with wraparound). Packetization is independent of encoding and of
/// socket sending.
/// </para>
/// </summary>
public sealed class RtpPacketizer
{
    private readonly byte _payloadType;
    private readonly int _maxPayloadSize;
    private ushort _sequence;
    private bool _started;

    /// <summary>SSRC identifying this media stream.</summary>
    public uint Ssrc { get; }

    /// <summary>Current sequence number (the next one to be used).</summary>
    public ushort Sequence => _sequence;

    public RtpPacketizer(
        uint ssrc,
        byte payloadType = Rtp.DefaultPayloadType,
        int maxPayloadSize = Rtp.DefaultMaxPayloadSize,
        ushort initialSequence = 0)
    {
        if (maxPayloadSize < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPayloadSize), "Payload size is too small.");
        }

        Ssrc = ssrc;
        _payloadType = payloadType;
        _maxPayloadSize = maxPayloadSize;
        _sequence = initialSequence;
    }

    /// <summary>
    /// Packetizes one access unit into RTP packets. The marker bit is set on the
    /// final packet of the access unit. Returns an empty list for empty input.
    /// </summary>
    public List<byte[]> Packetize(ReadOnlySpan<byte> annexB, uint timestamp)
    {
        var packets = new List<byte[]>();
        if (annexB.Length == 0)
        {
            return packets;
        }

        var nalUnits = Rtp.SplitAnnexB(annexB);
        if (nalUnits.Count == 0)
        {
            return packets;
        }

        for (var n = 0; n < nalUnits.Count; n++)
        {
            var nal = nalUnits[n];
            if (nal.Length == 0)
            {
                continue;
            }

            var isLastNal = n == nalUnits.Count - 1;

            if (nal.Length <= _maxPayloadSize)
            {
                packets.Add(BuildSingleNalPacket(nal, timestamp, marker: isLastNal));
            }
            else
            {
                AppendFuAPackets(packets, nal, timestamp, isLastNal);
            }
        }

        return packets;
    }

    private byte[] BuildSingleNalPacket(byte[] nal, uint timestamp, bool marker)
    {
        var packet = new byte[Rtp.FixedHeaderSize + nal.Length];
        var sequence = NextSequence();
        Rtp.WriteHeader(packet, marker, _payloadType, sequence, timestamp, Ssrc);
        nal.CopyTo(packet, Rtp.FixedHeaderSize);
        return packet;
    }

    private void AppendFuAPackets(List<byte[]> packets, byte[] nal, uint timestamp, bool lastNal)
    {
        var nalHeader = nal[0];
        var fuIndicator = (byte)((nalHeader & 0xE0) | Rtp.FuAType);
        var nalType = (byte)(nalHeader & 0x1F);

        var maxFragment = _maxPayloadSize - 2; // FU indicator + FU header
        var offset = 1; // skip the original NAL header

        while (offset < nal.Length)
        {
            var remaining = nal.Length - offset;
            var fragmentLength = Math.Min(maxFragment, remaining);

            var start = offset == 1;
            var end = offset + fragmentLength >= nal.Length;
            var marker = end && lastNal;

            var packet = new byte[Rtp.FixedHeaderSize + 2 + fragmentLength];
            var sequence = NextSequence();
            Rtp.WriteHeader(packet, marker, _payloadType, sequence, timestamp, Ssrc);

            packet[Rtp.FixedHeaderSize] = fuIndicator;
            packet[Rtp.FixedHeaderSize + 1] =
                (byte)((start ? 0x80 : 0x00) | (end ? 0x40 : 0x00) | nalType);

            Array.Copy(nal, offset, packet, Rtp.FixedHeaderSize + 2, fragmentLength);

            packets.Add(packet);
            offset += fragmentLength;
        }
    }

    private ushort NextSequence()
    {
        // UShort arithmetic wraps naturally 65535 -> 0.
        var value = _sequence;
        _sequence = unchecked((ushort)(_sequence + 1));
        _started = true;
        return value;
    }

    /// <summary>Whether at least one packet has been produced.</summary>
    public bool HasStarted => _started;
}
