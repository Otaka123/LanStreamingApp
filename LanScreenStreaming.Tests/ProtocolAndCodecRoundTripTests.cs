using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using LanScreenStreaming.Core.Capture;
using LanScreenStreaming.Core.Client;
using LanScreenStreaming.Core.Decoding;
using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Protocol;
using LanScreenStreaming.Core.Server;
using LanScreenStreaming.Core.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Round-trip tests for the H.264 pipeline helpers: the BGRA/NV12 color
/// converter and the binary video-frame protocol.
/// </summary>
public class ProtocolAndCodecRoundTripTests
{
    [Fact]
    public async Task H264_Encoder_Then_Decoder_ProducesAReconstructedFrame()
    {
        const int width = 320;
        const int height = 240;

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.FromArgb(64, 128, 192));
            graphics.FillRectangle(Brushes.Orange, 40, 40, 120, 80);
            graphics.FillRectangle(Brushes.Green, 180, 120, 100, 90);
        }

        var captured = new CapturedFrame
        {
            Bitmap = bitmap,
            Width = width,
            Height = height,
            CaptureTimestamp = DateTime.UtcNow.Ticks
        };

        // Encode several frames: the first frame may be buffered by the encoder.
        using var encoder = new MediaFoundationEncoder(NullLogger<MediaFoundationEncoder>.Instance);
        await encoder.InitializeAsync(width, height, 30, 2_000_000, false);

        var encodedFrames = new List<EncodedFrame>();
        for (var i = 0; i < 5; i++)
        {
            var encoded = await encoder.EncodeAsync(captured);
            if (encoded != null)
            {
                encodedFrames.Add(encoded);
            }
        }

        Assert.NotEmpty(encodedFrames);
        Assert.Contains(encodedFrames, f => f.IsKeyframe && f.Data.Length > 0);

        // Decode every produced frame; the decoder may need the in-band SPS/PPS
        // (carried on the keyframe) before it renegotiates its output type.
        using var decoder = new MediaFoundationDecoder(NullLogger<MediaFoundationDecoder>.Instance);
        await decoder.InitializeAsync(width, height, 30, false);

        DecodedFrame? decoded = null;
        foreach (var frame in encodedFrames)
        {
            decoded = await decoder.DecodeAsync(frame.Data);
            if (decoded != null)
            {
                break;
            }
        }

        Assert.NotNull(decoded);
        Assert.True(decoded!.Width > 0 && decoded.Height > 0);
        Assert.NotNull(decoded.RawData);
        Assert.Equal(decoded.Width * decoded.Height * 4, decoded.RawData!.Length);
    }

    [Fact]
    public async Task H264_Encoder_EmitsPeriodicKeyframes()
    {
        const int width = 320;
        const int height = 240;

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.FromArgb(30, 60, 90));
        }

        var captured = new CapturedFrame
        {
            Bitmap = bitmap,
            Width = width,
            Height = height,
            CaptureTimestamp = DateTime.UtcNow.Ticks
        };

        using var encoder = new MediaFoundationEncoder(NullLogger<MediaFoundationEncoder>.Instance);
        await encoder.InitializeAsync(width, height, 30, 2_000_000, false);

        var keyframes = 0;
        var total = 0;
        for (var i = 0; i < 90; i++)
        {
            captured.CaptureTimestamp = DateTime.UtcNow.Ticks;
            var encoded = await encoder.EncodeAsync(captured);
            if (encoded == null)
            {
                continue;
            }

            total++;
            if (encoded.IsKeyframe)
            {
                keyframes++;
            }
        }

        Assert.True(total > 0, "Encoder produced no frames at all");
        Assert.True(keyframes >= 2, $"Expected at least 2 keyframes in 90 frames, got {keyframes}");
    }

    [Fact]
    public void BgraToNv12_Then_Nv12ToBgra_PreservesColorsWithinTolerance()
    {
        const int width = 16;
        const int height = 16;

        var bgra = new byte[width * height * 4];
        var expected = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // NV12 uses 4:2:0 chroma. A grayscale ramp keeps chroma neutral
                // (so subsampling is lossless) while exercising per-pixel luma.
                var level = (byte)((x * 16 + y * 4) & 0xFF);
                var i = (y * width + x) * 4;
                bgra[i] = level;      // B
                bgra[i + 1] = level;  // G
                bgra[i + 2] = level;  // R
                bgra[i + 3] = 255;    // A
                expected[i] = level;
                expected[i + 1] = level;
                expected[i + 2] = level;
            }
        }

        var nv12 = new byte[YuvConverter.Nv12Size(width, height)];
        YuvConverter.BgraToNv12(bgra, width, height, width * 4, nv12, width, height);

        var decoded = new byte[width * height * 4];
        YuvConverter.Nv12ToBgra(nv12, width, height, decoded);

        for (var i = 0; i < expected.Length; i += 4)
        {
            Assert.InRange(Math.Abs(decoded[i] - expected[i]), 0, 4);         // B
            Assert.InRange(Math.Abs(decoded[i + 1] - expected[i + 1]), 0, 4); // G
            Assert.InRange(Math.Abs(decoded[i + 2] - expected[i + 2]), 0, 4); // R
            Assert.Equal(255, decoded[i + 3]);                                // A
        }
    }

    [Fact]
    public async Task SerializeVideoFrame_RoundTrips_WithBinaryPayload()
    {
        var data = new byte[1024];
        Random.Shared.NextBytes(data);

        var original = new VideoFramePacket
        {
            Data = data,
            IsKeyframe = true,
            FrameNumber = 42,
            CaptureTimestamp = 638_123_456_789_012_345
        };

        var packetBytes = PacketSerializer.SerializeVideoFrame(original);

        // The payload must be binary (no JSON/base64), so the packet is only a
        // few bytes larger than the raw frame data.
        Assert.True(packetBytes.Length < data.Length + 64);

        using var stream = new MemoryStream(packetBytes);
        var packet = await PacketSerializer.DeserializeAsync(stream);

        Assert.Equal(PacketType.VideoFrame, packet.Type);

        var restored = PacketSerializer.DeserializeVideoFrame(packet);
        Assert.NotNull(restored);
        Assert.Equal(original.FrameNumber, restored!.FrameNumber);
        Assert.Equal(original.CaptureTimestamp, restored.CaptureTimestamp);
        Assert.True(restored.IsKeyframe);
        Assert.Equal(original.Data, restored.Data);
    }

    [Fact]
    public async Task DeserializeAsync_ThrowsOnCorruptedPayload()
    {
        var original = new VideoFramePacket
        {
            Data = new byte[256],
            IsKeyframe = false,
            FrameNumber = 7,
            CaptureTimestamp = 123456789
        };

        var packetBytes = PacketSerializer.SerializeVideoFrame(original);

        // Corrupt the first payload byte (located right after the 24-byte header).
        packetBytes[Packet.HeaderSize] ^= 0xFF;

        using var stream = new MemoryStream(packetBytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => PacketSerializer.DeserializeAsync(stream));
    }

    [Fact]
    public async Task DeserializeAsync_RejectsOversizedPayloadLength_BeforeAllocating()
    {
        // Forge a header declaring a payload far above the protocol maximum.
        // The deserializer must reject it from the header alone, without
        // attempting a multi-GB allocation (audit C2).
        var header = new byte[Packet.HeaderSize];
        BinaryPrimitives.WriteUInt16LittleEndian(header, Packet.Magic);
        header[2] = Packet.Version;
        header[3] = (byte)PacketType.VideoFrame;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 1);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), PacketSerializer.MaxPayloadLength + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 0);

        using var stream = new MemoryStream(header);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => PacketSerializer.DeserializeAsync(stream));
        Assert.Contains("payload length", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Serialize_UsesPerConnectionSequence_WhenProvided()
    {
        var first = new PacketSerializer.PacketSequence();
        var second = new PacketSerializer.PacketSequence();

        var payload = new HelloPacket { Version = "1.0.0", Hostname = "test" };

        async Task<uint> SequenceOf(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            var packet = await PacketSerializer.DeserializeAsync(ms);
            return packet.Sequence;
        }

        var a1 = await SequenceOf(PacketSerializer.Serialize(PacketType.Hello, payload, first));
        var a2 = await SequenceOf(PacketSerializer.Serialize(PacketType.Hello, payload, first));
        var b1 = await SequenceOf(PacketSerializer.Serialize(PacketType.Hello, payload, second));

        Assert.Equal(1u, a1);
        Assert.Equal(2u, a2);
        Assert.Equal(1u, b1); // independent counter per connection
    }

    [Fact]
    public void SerializeVideoFrame_WritesLittleEndianHeader()
    {
        var frame = new VideoFramePacket
        {
            Data = new byte[] { 1, 2, 3 },
            IsKeyframe = false,
            FrameNumber = 1,
            CaptureTimestamp = 0
        };

        var bytes = PacketSerializer.SerializeVideoFrame(frame);

        Assert.Equal(Packet.Magic, BinaryPrimitives.ReadUInt16LittleEndian(bytes));
        Assert.Equal(Packet.Version, bytes[2]);
        Assert.Equal((byte)PacketType.VideoFrame, bytes[3]);
    }

    [Theory]
    [InlineData(1280, 720, 30)]
    [InlineData(1920, 1080, 60)]
    public async Task H264_Encoder_ProducesFrames_AtStreamResolutions(int width, int height, int fps)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.FromArgb(40, 80, 120));
            graphics.FillRectangle(Brushes.Orange, 10, 10, width / 3, height / 3);
            graphics.FillRectangle(Brushes.Green, width / 2, height / 2, width / 3, height / 3);
        }

        var captured = new CapturedFrame
        {
            Bitmap = bitmap,
            Width = width,
            Height = height,
            CaptureTimestamp = DateTime.UtcNow.Ticks
        };

        using var encoder = new MediaFoundationEncoder(NullLogger<MediaFoundationEncoder>.Instance);
        await encoder.InitializeAsync(width, height, fps, 10_000_000, true);

        var produced = 0;
        for (var i = 0; i < 30; i++)
        {
            captured.CaptureTimestamp = DateTime.UtcNow.Ticks;
            var encoded = await encoder.EncodeAsync(captured);
            if (encoded != null && encoded.Data.Length > 0)
            {
                produced++;
            }
        }

        Assert.True(produced > 0, $"Encoder produced no frames at {width}x{height}@{fps}");
    }

    [Fact]
    public async Task Encoder_ReportsIdentity_AndFallsBackToSoftwareWhenNoHardware()
    {
        const int width = 320;
        const int height = 240;

        using var encoder = new MediaFoundationEncoder(NullLogger<MediaFoundationEncoder>.Instance);

        // Requesting hardware must never fail: either a working hardware encoder is
        // selected, or the software encoder is used as a fallback (P1-08).
        await encoder.InitializeAsync(width, height, 30, 2_000_000, useHardware: true);
        encoder.SetTargetFps(15);

        // The reported identity must agree with the acceleration flag.
        Assert.False(string.IsNullOrWhiteSpace(encoder.EncoderIdentity));
        Assert.Equal(
            encoder.IsHardwareAccelerated,
            encoder.EncoderIdentity.Contains("hardware", StringComparison.OrdinalIgnoreCase));

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.FromArgb(10, 20, 30));
        }

        var captured = new CapturedFrame
        {
            Bitmap = bitmap,
            Width = width,
            Height = height,
            CaptureTimestamp = DateTime.UtcNow.Ticks
        };

        // Whichever encoder was selected must really produce output (a hardware or
        // asynchronous candidate is verified by an initialization probe).
        var produced = 0;
        for (var i = 0; i < 10; i++)
        {
            captured.CaptureTimestamp = DateTime.UtcNow.Ticks;
            var encoded = await encoder.EncodeAsync(captured);
            if (encoded is { Data.Length: > 0 })
            {
                produced++;
            }
        }

        Assert.True(produced > 0, "Selected encoder produced no frames");
    }

    [Fact]
    public async Task EndToEnd_ServerBroadcasts_ClientReceivesAndDecodes()
    {
        const int width = 640;
        const int height = 360;
        const int fps = 30;

        var sessionManager = new SessionManager(
            NullLogger<SessionManager>.Instance, NullLoggerFactory.Instance);
        var server = new StreamServer(sessionManager, NullLogger<StreamServer>.Instance)
        {
            TlsCertificate = TestCertificates.Create()
        };

        await server.StartAsync(IPAddress.Loopback, 0, string.Empty, width, height, fps, 2_000_000);
        var port = ((IPEndPoint)server.LocalEndPoint!).Port;

        var client = new StreamClient(NullLogger<StreamClient>.Instance);

        using var decoder = new MediaFoundationDecoder(NullLogger<MediaFoundationDecoder>.Instance);
        var decoderInitialized = false;
        var decodedTcs = new TaskCompletionSource<DecodedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

        client.FrameReceived += (_, e) =>
        {
            try
            {
                if (!decoderInitialized)
                {
                    decoder.InitializeAsync(width, height, fps, false).GetAwaiter().GetResult();
                    decoderInitialized = true;
                }

                var decoded = decoder.DecodeAsync(e.AccessUnit.Data).GetAwaiter().GetResult();
                if (decoded?.RawData != null)
                {
                    decodedTcs.TrySetResult(decoded);
                }
            }
            catch (Exception ex)
            {
                decodedTcs.TrySetException(ex);
            }
        };

        await client.ConnectAsync("127.0.0.1", port);

        for (var i = 0; i < 200 && client.ConnectionState != ConnectionState.Streaming; i++)
        {
            await Task.Delay(50);
        }

        Assert.Equal(ConnectionState.Streaming, client.ConnectionState);

        // The broadcast only reaches sessions whose server-side state reached
        // Streaming; guard against a regression where the session stays
        // Disconnected (which silently drops every frame).
        Assert.Contains(sessionManager.GetAllSessions(), s => s.ConnectionState == ConnectionState.Streaming);

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.FromArgb(40, 80, 120));
            graphics.FillRectangle(Brushes.Orange, 10, 10, 200, 120);
        }

        var captured = new CapturedFrame
        {
            Bitmap = bitmap,
            Width = width,
            Height = height,
            CaptureTimestamp = DateTime.UtcNow.Ticks
        };

        using var encoder = new MediaFoundationEncoder(NullLogger<MediaFoundationEncoder>.Instance);
        await encoder.InitializeAsync(width, height, fps, 2_000_000, false);

        for (var i = 0; i < 90 && !decodedTcs.Task.IsCompleted; i++)
        {
            captured.CaptureTimestamp = DateTime.UtcNow.Ticks;
            var encoded = await encoder.EncodeAsync(captured);
            if (encoded == null)
            {
                await Task.Delay(10);
                continue;
            }

            await server.BroadcastFrameAsync(encoded);
            await Task.Delay(10);
        }

        var completed = await Task.WhenAny(decodedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(completed == decodedTcs.Task, "No frame was decoded within the timeout");

        var result = await decodedTcs.Task;
        Assert.True(result.Width > 0 && result.Height > 0);

        await client.DisconnectAsync("test complete");
        await server.StopAsync();
        server.Dispose();
        sessionManager.Dispose();
        client.Dispose();
    }
}
