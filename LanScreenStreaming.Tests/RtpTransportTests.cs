using System.IO;
using LanScreenStreaming.Core.Media;
using Xunit;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Unit tests for the RTP/H.264 media plane: packetization (RFC 6184 single-NAL +
/// FU-A) and receiver reassembly (reorder, loss, duplicates, malformed input).
/// These run without sockets or the application, per the migration design §10.4–10.5.
/// </summary>
public class RtpTransportTests
{
    private const uint Ssrc = 0x11223344;

    private static byte[] AnnexB(params byte[][] nals)
    {
        using var ms = new MemoryStream();
        foreach (var nal in nals)
        {
            ms.Write(new byte[] { 0x00, 0x00, 0x00, 0x01 });
            ms.Write(nal);
        }
        return ms.ToArray();
    }

    private static byte[] Nal(byte header, int payloadLength)
    {
        var nal = new byte[1 + payloadLength];
        nal[0] = header;
        for (var i = 0; i < payloadLength; i++)
        {
            nal[i + 1] = (byte)(i & 0xFF);
        }
        return nal;
    }

    // ----- P1-03: packetizer ------------------------------------------------

    [Fact]
    public void Packetize_SingleSmallNal_ProducesOnePacket_WithMarkerAndFields()
    {
        var nal = Nal(0x65, 100); // IDR slice
        var au = AnnexB(nal);

        var packetizer = new RtpPacketizer(Ssrc, payloadType: 96, maxPayloadSize: 1200, initialSequence: 7);
        var packets = packetizer.Packetize(au, timestamp: 90000);

        var packet = Assert.Single(packets);
        Assert.True(Rtp.TryParse(packet, out var header));
        Assert.True(header.Marker);
        Assert.Equal(96, header.PayloadType);
        Assert.Equal((ushort)7, header.SequenceNumber);
        Assert.Equal(90000u, header.Timestamp);
        Assert.Equal(Ssrc, header.Ssrc);
        Assert.Equal(Rtp.Version, packet[0] >> 6);
        Assert.Equal(nal, packet.AsSpan(header.PayloadOffset, header.PayloadLength).ToArray());
    }

    [Fact]
    public void Packetize_MultiNalAccessUnit_SetsMarkerOnlyOnLastPacket()
    {
        var au = AnnexB(Nal(0x67, 20), Nal(0x68, 8), Nal(0x65, 50)); // SPS, PPS, IDR
        var packetizer = new RtpPacketizer(Ssrc, 96, 1200, 0);
        var packets = packetizer.Packetize(au, 1000);

        Assert.Equal(3, packets.Count);
        for (var i = 0; i < packets.Count; i++)
        {
            Assert.True(Rtp.TryParse(packets[i], out var header));
            Assert.Equal(i == packets.Count - 1, header.Marker);
        }
    }

    [Fact]
    public void Packetize_LargeNal_UsesFuA_AndPayloadNeverExceedsLimit()
    {
        const int maxPayload = 1200;
        var au = AnnexB(Nal(0x65, 5000));

        var packetizer = new RtpPacketizer(Ssrc, 96, maxPayload, 0);
        var packets = packetizer.Packetize(au, 123);

        Assert.True(packets.Count > 1, "A 5000-byte NAL must be fragmented");

        foreach (var packet in packets)
        {
            Assert.True(Rtp.TryParse(packet, out var header));
            Assert.True(header.PayloadLength <= maxPayload, $"payload {header.PayloadLength} > {maxPayload}");
            Assert.Equal(Rtp.FuAType, packet[header.PayloadOffset] & 0x1F);
        }

        // First FU-A fragment: start bit set, end bit clear.
        Assert.True(Rtp.TryParse(packets[0], out var first));
        Assert.True((packets[0][first.PayloadOffset + 1] & 0x80) != 0);

        // Last FU-A fragment: end bit set, marker set.
        Assert.True(Rtp.TryParse(packets[^1], out var last));
        Assert.True((packets[^1][last.PayloadOffset + 1] & 0x40) != 0);
        Assert.True(last.Marker);
    }

    [Fact]
    public void Packetize_RoundTrip_ReassemblesToOriginalAnnexB()
    {
        var au = AnnexB(Nal(0x67, 40), Nal(0x65, 6000), Nal(0x41, 300));

        var packetizer = new RtpPacketizer(Ssrc, 96, 1200, 0);
        var packets = packetizer.Packetize(au, 5000);

        var receiver = new RtpReceiver();
        var completed = new List<byte[]>();
        foreach (var packet in packets)
        {
            completed.AddRange(receiver.Process(packet));
        }

        var result = Assert.Single(completed);
        Assert.Equal(au, result);
        Assert.Equal(0, receiver.Statistics.Lost);
        Assert.False(receiver.KeyframeNeeded);
    }

    [Fact]
    public void Sequence_WrapsAround_From65535ToZero()
    {
        var au = AnnexB(Nal(0x65, 10));
        var packetizer = new RtpPacketizer(Ssrc, 96, 1200, initialSequence: 65534);

        var first = packetizer.Packetize(au, 1);
        var second = packetizer.Packetize(au, 2);
        var third = packetizer.Packetize(au, 3);

        Assert.True(Rtp.TryParse(first[0], out var h1));
        Assert.True(Rtp.TryParse(second[0], out var h2));
        Assert.True(Rtp.TryParse(third[0], out var h3));

        Assert.Equal((ushort)65534, h1.SequenceNumber);
        Assert.Equal((ushort)65535, h2.SequenceNumber);
        Assert.Equal((ushort)0, h3.SequenceNumber);
    }

    // ----- P1-04: receiver --------------------------------------------------

    [Fact]
    public void Receiver_ReordersOutOfOrderPackets_AfterSynchronization()
    {
        var packetizer = new RtpPacketizer(Ssrc, 96, 1200, 0);

        // First AU syncs the receiver.
        var syncAu = AnnexB(Nal(0x65, 20));
        var syncPackets = packetizer.Packetize(syncAu, 1000);
        var receiver = new RtpReceiver();
        foreach (var p in syncPackets)
        {
            receiver.Process(p);
        }

        // Second AU is large (multiple packets) and fed in reverse order.
        var au = AnnexB(Nal(0x65, 4000));
        var packets = packetizer.Packetize(au, 2000);
        Assert.True(packets.Count >= 3);

        var completed = new List<byte[]>();
        for (var i = packets.Count - 1; i >= 0; i--)
        {
            completed.AddRange(receiver.Process(packets[i]));
        }

        var result = Assert.Single(completed);
        Assert.Equal(au, result);
        Assert.Equal(0, receiver.Statistics.Lost);
    }

    [Fact]
    public void Receiver_DropsDuplicate_AndCountsIt()
    {
        var au = AnnexB(Nal(0x65, 30));
        var packetizer = new RtpPacketizer(Ssrc, 96, 1200, 0);
        var packets = packetizer.Packetize(au, 100);

        var receiver = new RtpReceiver();
        foreach (var p in packets)
        {
            receiver.Process(p);
        }

        // Re-send the same packet: it must be dropped as a duplicate.
        receiver.Process(packets[0]);

        Assert.Equal(1, receiver.Statistics.Duplicates);
        Assert.Equal(1, receiver.Statistics.CompletedAccessUnits);
    }

    [Fact]
    public void Receiver_MissingPacket_DiscardsAccessUnit_AndRequestsKeyframe()
    {
        // Build an AU with three packets, then remove the middle one.
        var au = AnnexB(Nal(0x65, 4000));
        var packetizer = new RtpPacketizer(Ssrc, 96, 1200, 0);
        var packets = packetizer.Packetize(au, 100);
        Assert.True(packets.Count >= 3);

        var receiver = new RtpReceiver();
        receiver.Process(packets[0]);
        var tail = receiver.Process(packets[^1]); // skip packets[1..^1]
        Assert.Empty(tail);

        // A receive timeout would flush the stalled gap.
        receiver.Flush();

        Assert.True(receiver.Statistics.Lost >= 1);
        Assert.True(receiver.KeyframeNeeded);
        Assert.True(receiver.Statistics.IncompleteAccessUnits >= 1);
    }

    [Fact]
    public void Receiver_MalformedPackets_AreCountedAndIgnored()
    {
        var receiver = new RtpReceiver();

        // Too short to hold the fixed header.
        receiver.Process(new byte[] { 0x80, 0x60, 0x00 });
        Assert.Equal(1, receiver.Statistics.Malformed);

        // Wrong RTP version (top two bits must be 2).
        var badVersion = new byte[Rtp.FixedHeaderSize + 4];
        badVersion[0] = 0x00; // version 0
        receiver.Process(badVersion);
        Assert.Equal(2, receiver.Statistics.Malformed);

        Assert.Equal(0, receiver.Statistics.CompletedAccessUnits);
    }

    [Fact]
    public void Receiver_Wraparound_ReassemblesBothAccessUnits()
    {
        var packetizer = new RtpPacketizer(Ssrc, 96, 1200, initialSequence: 65534);
        var receiver = new RtpReceiver();

        var au1 = AnnexB(Nal(0x65, 10));
        var au2 = AnnexB(Nal(0x41, 10));

        var completed = new List<byte[]>();
        foreach (var p in packetizer.Packetize(au1, 1))
        {
            completed.AddRange(receiver.Process(p));
        }
        foreach (var p in packetizer.Packetize(au2, 2))
        {
            completed.AddRange(receiver.Process(p));
        }

        Assert.Equal(2, completed.Count);
        Assert.Equal(au1, completed[0]);
        Assert.Equal(au2, completed[1]);
        Assert.Equal(0, receiver.Statistics.Lost);
    }

    [Fact]
    public void Receiver_FarAheadSequence_Resyncs_WithoutPoisoningLossStats()
    {
        var au1 = AnnexB(Nal(0x65, 20));
        var au2 = AnnexB(Nal(0x41, 20));

        var packetizer = new RtpPacketizer(Ssrc, 96, 1200, initialSequence: 0);
        var receiver = new RtpReceiver();

        // First AU establishes the baseline (sequence 0).
        var completed = new List<byte[]>();
        foreach (var p in packetizer.Packetize(au1, 1000))
        {
            completed.AddRange(receiver.Process(p));
        }
        Assert.Single(completed);

        // A packet ~5000 sequences ahead (spoofed or massive loss) must not drag
        // the expected sequence forward: it is ignored, the receiver resyncs and
        // asks for a keyframe (audit M2).
        var farAhead = new RtpPacketizer(Ssrc, 96, 1200, initialSequence: 5000);
        receiver.Process(farAhead.Packetize(au2, 2000)[0]);

        Assert.Equal(1, receiver.Statistics.Ignored);
        Assert.Equal(0, receiver.Statistics.Lost);
        Assert.True(receiver.KeyframeNeeded);

        // The next in-order packet re-establishes the baseline and the stream
        // resumes without any phantom loss being counted.
        completed.Clear();
        foreach (var p in packetizer.Packetize(au2, 3000))
        {
            completed.AddRange(receiver.Process(p));
        }

        Assert.Single(completed);
        Assert.Equal(au2, completed[0]);
        Assert.Equal(0, receiver.Statistics.Lost);
    }

    [Fact]
    public void SplitAnnexB_HandlesThreeAndFourByteStartCodes()
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x11 }); // 4-byte + SPS
        ms.Write(new byte[] { 0x00, 0x00, 0x01, 0x68, 0x22, 0x33 }); // 3-byte + PPS
        var data = ms.ToArray();

        var nals = Rtp.SplitAnnexB(data);

        Assert.Equal(2, nals.Count);
        Assert.Equal(new byte[] { 0x67, 0x11 }, nals[0]);
        Assert.Equal(new byte[] { 0x68, 0x22, 0x33 }, nals[1]);
    }
}
