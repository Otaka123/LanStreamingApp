using System.Buffers.Binary;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Constants and fixed-header helpers for RTP (RFC 3550) carrying H.264
/// (RFC 6184). Only the behaviour required by this application is implemented:
/// the 12-byte fixed header, single-NAL, FU-A fragmentation, and STAP-A parsing.
/// </summary>
public static class Rtp
{
    /// <summary>RTP fixed header size (no CSRCs / extension).</summary>
    public const int FixedHeaderSize = 12;

    /// <summary>RTP version carried by this application.</summary>
    public const int Version = 2;

    /// <summary>Default dynamic payload type for H.264 (RFC 6184).</summary>
    public const byte DefaultPayloadType = 96;

    /// <summary>RTP timestamp clock rate for H.264 video (RFC 6184): 90 kHz.</summary>
    public const int ClockRate = 90_000;

    /// <summary>RTP payload type identifying an FU-A fragment (RFC 6184).</summary>
    public const byte FuAType = 28;

    /// <summary>RTP payload type identifying a STAP-A aggregate (RFC 6184).</summary>
    public const byte StapAType = 24;

    /// <summary>
    /// Conservative default payload size to stay below typical 1500-byte MTU
    /// once IP (20) + UDP (8) + RTP (12) headers are accounted for.
    /// </summary>
    public const int DefaultMaxPayloadSize = 1200;

    /// <summary>
    /// Reorder-buffer depth for a LAN. Wired Ethernet almost never reorders;
    /// keeping this small avoids adding tens of milliseconds of delay.
    /// </summary>
    public const int DefaultMaxBufferedPackets = 16;

    /// <summary>
    /// How long the receiver waits before stepping past a stalled sequence gap.
    /// </summary>
    public const int DefaultFlushIntervalMs = 30;

    /// <summary>Annex-B 4-byte start code prefix.</summary>
    public static readonly byte[] StartCode = { 0x00, 0x00, 0x00, 0x01 };

    /// <summary>
    /// Parsed view over an RTP packet. <see cref="PayloadOffset"/> / <see cref="PayloadLength"/>
    /// describe the payload slice within the original packet bytes.
    /// </summary>
    public readonly struct Header
    {
        public bool Valid { get; init; }
        public bool Marker { get; init; }
        public byte PayloadType { get; init; }
        public ushort SequenceNumber { get; init; }
        public uint Timestamp { get; init; }
        public uint Ssrc { get; init; }
        public int PayloadOffset { get; init; }
        public int PayloadLength { get; init; }
    }

    /// <summary>
    /// Writes the 12-byte RTP fixed header into <paramref name="destination"/>.
    /// </summary>
    public static void WriteHeader(
        Span<byte> destination, bool marker, byte payloadType,
        ushort sequenceNumber, uint timestamp, uint ssrc)
    {
        destination[0] = (byte)((Version << 6) | 0 /* no padding, no extension, CC=0 */);
        destination[1] = (byte)((marker ? 0x80 : 0x00) | (payloadType & 0x7F));
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), sequenceNumber);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), ssrc);
    }

    /// <summary>
    /// Parses the RTP fixed header. Returns false for malformed/truncated packets,
    /// wrong version, or invalid padding.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out Header header)
    {
        header = default;

        if (packet.Length < FixedHeaderSize)
        {
            return false;
        }

        var first = packet[0];
        if ((first >> 6) != Version)
        {
            return false;
        }

        var csrcCount = first & 0x0F;
        var hasExtension = (first & 0x10) != 0;
        var hasPadding = (first & 0x20) != 0;

        var headerLength = FixedHeaderSize + csrcCount * 4;
        if (packet.Length < headerLength)
        {
            return false;
        }

        if (hasExtension)
        {
            if (packet.Length < headerLength + 4)
            {
                return false;
            }

            var extensionWords = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(headerLength + 2, 2));
            headerLength += 4 + extensionWords * 4;
            if (packet.Length < headerLength)
            {
                return false;
            }
        }

        var payloadEnd = packet.Length;
        if (hasPadding)
        {
            var paddingLength = packet[packet.Length - 1];
            if (paddingLength == 0 || paddingLength > packet.Length - headerLength)
            {
                return false;
            }
            payloadEnd -= paddingLength;
        }

        header = new Header
        {
            Valid = true,
            Marker = (packet[1] & 0x80) != 0,
            PayloadType = (byte)(packet[1] & 0x7F),
            SequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2)),
            Timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4)),
            Ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4)),
            PayloadOffset = headerLength,
            PayloadLength = payloadEnd - headerLength
        };

        return true;
    }

    /// <summary>
    /// Splits an Annex-B byte stream into NAL units (payloads without start codes).
    /// </summary>
    public static List<byte[]> SplitAnnexB(ReadOnlySpan<byte> annexB)
    {
        var nalUnits = new List<byte[]>();
        var i = 0;
        var nalStart = -1;

        while (i < annexB.Length)
        {
            // 4-byte start code takes priority over 3-byte.
            var len = StartCodeLength(annexB, i);
            if (len > 0)
            {
                if (nalStart >= 0)
                {
                    nalUnits.Add(annexB.Slice(nalStart, i - nalStart).ToArray());
                }
                i += len;
                nalStart = i;
            }
            else
            {
                i++;
            }
        }

        if (nalStart >= 0 && nalStart < annexB.Length)
        {
            nalUnits.Add(annexB.Slice(nalStart).ToArray());
        }

        return nalUnits;
    }

    private static int StartCodeLength(ReadOnlySpan<byte> data, int index)
    {
        if (index + 3 < data.Length &&
            data[index] == 0 && data[index + 1] == 0 &&
            data[index + 2] == 0 && data[index + 3] == 1)
        {
            return 4;
        }

        if (index + 2 < data.Length &&
            data[index] == 0 && data[index + 1] == 0 && data[index + 2] == 1)
        {
            return 3;
        }

        return 0;
    }
}
