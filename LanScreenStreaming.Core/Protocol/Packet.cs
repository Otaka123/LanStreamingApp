namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// Binary packet structure for the custom protocol.
/// Header size: 24 bytes
/// - Magic: 2 bytes (0x4C53 = "LS")
/// - Version: 1 byte (0x01)
/// - Type: 1 byte (PacketType enum)
/// - Sequence: 4 bytes (uint32)
/// - Timestamp: 8 bytes (int64)
/// - Payload Length: 4 bytes (uint32)
/// - CRC32: 4 bytes (uint32)
/// Implements Requirements 8.1-8.4
/// </summary>
public class Packet
{
    /// <summary>
    /// Magic number for protocol identification (0x4C53 = "LS")
    /// </summary>
    public const ushort Magic = 0x4C53;

    /// <summary>
    /// Protocol version (0x01)
    /// </summary>
    public const byte Version = 0x01;

    /// <summary>
    /// Packet header size in bytes
    /// </summary>
    public const int HeaderSize = 24;

    /// <summary>
    /// Packet type
    /// </summary>
    public PacketType Type { get; set; }

    /// <summary>
    /// Sequence number for packet ordering
    /// </summary>
    public uint Sequence { get; set; }

    /// <summary>
    /// Timestamp in ticks (100-nanosecond intervals)
    /// </summary>
    public long Timestamp { get; set; }

    /// <summary>
    /// Payload length in bytes
    /// </summary>
    public uint PayloadLength { get; set; }

    /// <summary>
    /// CRC32 checksum of header + payload
    /// </summary>
    public uint Crc32 { get; set; }

    /// <summary>
    /// Serialized payload data
    /// </summary>
    public byte[] Payload { get; set; } = Array.Empty<byte>();

    /// <summary>
    /// Total packet size in bytes (header + payload)
    /// </summary>
    public int TotalSize => HeaderSize + (int)PayloadLength;
}
