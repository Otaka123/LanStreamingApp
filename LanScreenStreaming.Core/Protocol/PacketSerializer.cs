using System.Buffers.Binary;
using System.Text.Json;
using System.IO;

namespace LanScreenStreaming.Core.Protocol;

/// <summary>
/// Serializer for binary protocol packets with CRC32 validation.
/// Implements Requirements 8.5-8.7, 29.1-29.2
/// </summary>
public static class PacketSerializer
{
    private static int _sequenceNumber = 0;

    /// <summary>
    /// Upper bound for a declared packet payload. The largest legitimate frame is
    /// a 1080p IDR (well under 1 MB); 16 MB leaves generous headroom while stopping
    /// a hostile or corrupted peer from forcing a multi-GB allocation with a
    /// forged <c>payloadLength</c> field.
    /// </summary>
    public const uint MaxPayloadLength = 16 * 1024 * 1024;

    /// <summary>
    /// Per-connection packet sequence counter. Each TCP session (and each UDP
    /// control endpoint) owns one so sequence numbers are monotonic per
    /// connection instead of being shared process-wide.
    /// </summary>
    public sealed class PacketSequence
    {
        private int _value;

        /// <summary>Returns the next sequence number for this connection.</summary>
        public uint Next() => (uint)Interlocked.Increment(ref _value);
    }

    /// <summary>
    /// Serializes a packet with the given payload to binary format.
    /// </summary>
    /// <typeparam name="T">Payload type</typeparam>
    /// <param name="packetType">Packet type</param>
    /// <param name="payload">Payload object</param>
    /// <param name="sequence">Optional per-connection sequence counter; when null a shared counter is used</param>
    /// <returns>Serialized packet bytes</returns>
    public static byte[] Serialize<T>(PacketType packetType, T payload, PacketSequence? sequence = null)
    {
        // Serialize payload to JSON
        var payloadJson = JsonSerializer.Serialize(payload);
        var payloadBytes = System.Text.Encoding.UTF8.GetBytes(payloadJson);

        // Create packet
        var packet = new Packet
        {
            Type = packetType,
            Sequence = sequence?.Next() ?? (uint)Interlocked.Increment(ref _sequenceNumber),
            Timestamp = DateTime.UtcNow.Ticks,
            PayloadLength = (uint)payloadBytes.Length,
            Payload = payloadBytes
        };

        // Calculate CRC32 over header + payload
        var headerBytes = SerializeHeader(packet);
        var dataToCrc = new byte[Packet.HeaderSize + payloadBytes.Length];
        Buffer.BlockCopy(headerBytes, 0, dataToCrc, 0, Packet.HeaderSize);
        Buffer.BlockCopy(payloadBytes, 0, dataToCrc, Packet.HeaderSize, payloadBytes.Length);
        packet.Crc32 = Crc32.Compute(dataToCrc);

        // Serialize full packet with CRC
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        writer.Write(Packet.Magic);
        writer.Write(Packet.Version);
        writer.Write((byte)packet.Type);
        writer.Write(packet.Sequence);
        writer.Write(packet.Timestamp);
        writer.Write(packet.PayloadLength);
        writer.Write(packet.Crc32);
        writer.Write(packet.Payload);

        return ms.ToArray();
    }

    /// <summary>
    /// Deserializes a packet from network stream with CRC32 validation.
    /// </summary>
    /// <param name="stream">Network stream to read from</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Deserialized packet</returns>
    /// <exception cref="InvalidDataException">Thrown on magic/version mismatch or CRC failure</exception>
    public static async Task<Packet> DeserializeAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        // Read header (24 bytes)
        var headerBuffer = new byte[Packet.HeaderSize];
        int bytesRead = await ReadExactAsync(stream, headerBuffer, 0, Packet.HeaderSize, cancellationToken);
        
        if (bytesRead < Packet.HeaderSize)
        {
            throw new InvalidDataException("Incomplete packet header");
        }

        using var reader = new BinaryReader(new MemoryStream(headerBuffer));
        
        ushort magic = reader.ReadUInt16();
        byte version = reader.ReadByte();
        byte type = reader.ReadByte();
        uint sequence = reader.ReadUInt32();
        long timestamp = reader.ReadInt64();
        uint payloadLength = reader.ReadUInt32();
        uint crc32 = reader.ReadUInt32();

        // Validate magic number
        if (magic != Packet.Magic)
        {
            throw new InvalidDataException($"Invalid magic number: 0x{magic:X4} (expected 0x{Packet.Magic:X4})");
        }

        // Validate version
        if (version != Packet.Version)
        {
            throw new InvalidDataException($"Unsupported protocol version: {version} (expected {Packet.Version})");
        }

        // Reject absurd payload lengths before allocating: a forged header could
        // otherwise claim gigabytes and exhaust memory (audit C2).
        if (payloadLength > MaxPayloadLength)
        {
            throw new InvalidDataException(
                $"Packet payload length {payloadLength} exceeds maximum {MaxPayloadLength}");
        }

        // Read payload
        var payload = new byte[payloadLength];
        if (payloadLength > 0)
        {
            bytesRead = await ReadExactAsync(stream, payload, 0, (int)payloadLength, cancellationToken);
            
            if (bytesRead < payloadLength)
            {
                throw new InvalidDataException("Incomplete packet payload");
            }
        }

        // Validate CRC32 (compute over header with CRC=0 + payload)
        // Zero out the CRC field in the header for computation
        var headerForCrc = new byte[Packet.HeaderSize];
        Buffer.BlockCopy(headerBuffer, 0, headerForCrc, 0, Packet.HeaderSize);
        // CRC is at offset 20 (4 bytes before end of header)
        headerForCrc[20] = 0;
        headerForCrc[21] = 0;
        headerForCrc[22] = 0;
        headerForCrc[23] = 0;
        
        var dataToCrc = new byte[Packet.HeaderSize + payloadLength];
        Buffer.BlockCopy(headerForCrc, 0, dataToCrc, 0, Packet.HeaderSize);
        Buffer.BlockCopy(payload, 0, dataToCrc, Packet.HeaderSize, (int)payloadLength);
        
        uint computedCrc = Crc32.Compute(dataToCrc);
        if (computedCrc != crc32)
        {
            throw new InvalidDataException($"CRC32 mismatch: computed 0x{computedCrc:X8}, expected 0x{crc32:X8}");
        }

        return new Packet
        {
            Type = (PacketType)type,
            Sequence = sequence,
            Timestamp = timestamp,
            PayloadLength = payloadLength,
            Crc32 = crc32,
            Payload = payload
        };
    }

    /// <summary>
    /// Deserializes the payload from a packet to the specified type.
    /// </summary>
    /// <typeparam name="T">Payload type</typeparam>
    /// <param name="packet">Packet with payload</param>
    /// <returns>Deserialized payload object</returns>
    public static T? DeserializePayload<T>(Packet packet)
    {
        if (packet.Payload == null || packet.Payload.Length == 0)
        {
            return default;
        }

        var payloadJson = System.Text.Encoding.UTF8.GetString(packet.Payload);
        return JsonSerializer.Deserialize<T>(payloadJson);
    }

    /// <summary>
    /// Fixed size of a binary video-frame payload prefix:
    /// FrameNumber (8) + CaptureTimestamp (8) + Flags (1).
    /// </summary>
    private const int VideoFramePayloadFixedSize = 17;

    /// <summary>
    /// Serializes a video frame with a compact binary payload instead of
    /// JSON + base64. This removes the ~33% base64 overhead and the per-frame
    /// JSON parse cost, which is essential for low-latency streaming.
    /// </summary>
    /// <param name="frame">Video frame to serialize</param>
    /// <param name="sequence">Optional per-connection sequence counter; when null a shared counter is used</param>
    /// <returns>Serialized packet bytes</returns>
    public static byte[] SerializeVideoFrame(VideoFramePacket frame, PacketSequence? sequence = null)
    {
        ArgumentNullException.ThrowIfNull(frame);

        var data = frame.Data ?? Array.Empty<byte>();
        var payloadLength = VideoFramePayloadFixedSize + data.Length;
        var buffer = new byte[Packet.HeaderSize + payloadLength];
        var span = buffer.AsSpan();

        // Header
        BinaryPrimitives.WriteUInt16LittleEndian(span, Packet.Magic);
        span[2] = Packet.Version;
        span[3] = (byte)PacketType.VideoFrame;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4), sequence?.Next() ?? (uint)Interlocked.Increment(ref _sequenceNumber));
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(8), frame.CaptureTimestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16), (uint)payloadLength);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20), 0); // CRC placeholder (zeroed for computation)

        // Payload
        var payload = span.Slice(Packet.HeaderSize);
        BinaryPrimitives.WriteInt64LittleEndian(payload, frame.FrameNumber);
        BinaryPrimitives.WriteInt64LittleEndian(payload.Slice(8), frame.CaptureTimestamp);
        payload[16] = (byte)(frame.IsKeyframe ? 1 : 0);
        data.CopyTo(payload.Slice(VideoFramePayloadFixedSize));

        // CRC32 over header (with CRC field zeroed) + payload
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20), Crc32.Compute(buffer));

        return buffer;
    }

    /// <summary>
    /// Deserializes a binary video-frame payload produced by
    /// <see cref="SerializeVideoFrame"/>.
    /// </summary>
    /// <param name="packet">Packet with a binary video-frame payload</param>
    /// <returns>Deserialized video frame, or null if the payload is invalid</returns>
    public static VideoFramePacket? DeserializeVideoFrame(Packet packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        var payload = packet.Payload;
        if (payload == null || payload.Length < VideoFramePayloadFixedSize)
        {
            return null;
        }

        var span = payload.AsSpan();
        return new VideoFramePacket
        {
            FrameNumber = BinaryPrimitives.ReadInt64LittleEndian(span),
            CaptureTimestamp = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(8)),
            IsKeyframe = (span[16] & 1) != 0,
            Data = span.Slice(VideoFramePayloadFixedSize).ToArray()
        };
    }

    /// <summary>
    /// Serializes packet header to bytes.
    /// </summary>
    private static byte[] SerializeHeader(Packet packet)
    {
        using var ms = new MemoryStream(Packet.HeaderSize);
        using var writer = new BinaryWriter(ms);

        writer.Write(Packet.Magic);
        writer.Write(Packet.Version);
        writer.Write((byte)packet.Type);
        writer.Write(packet.Sequence);
        writer.Write(packet.Timestamp);
        writer.Write(packet.PayloadLength);
        writer.Write(0); // Placeholder for CRC32

        return ms.ToArray();
    }

    /// <summary>
    /// Reads exactly the specified number of bytes from stream.
    /// </summary>
    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            int read = await stream.ReadAsync(buffer, offset + totalRead, count - totalRead, cancellationToken);
            if (read == 0)
            {
                break; // End of stream
            }
            totalRead += read;
        }
        return totalRead;
    }
}
