namespace LanScreenStreaming.Core.Encoding;

/// <summary>
/// High-performance managed color converter between BGRA32 (screen capture) and
/// NV12 (the uncompressed format required by the Media Foundation H.264 codecs).
/// <para>
/// BT.709 studio-swing (limited range) coefficients are used, which is the standard
/// color space for HD H.264. Both the encoder (BGRA -> NV12) and the decoder
/// (NV12 -> BGRA) use this converter, so the round trip stays visually consistent.
/// </para>
/// </summary>
public static class YuvConverter
{
    private const int ParallelHeightThreshold = 360;

    // Single-entry cache of the geometry-dependent offset maps. The encoder runs at
    // a fixed resolution, so this removes both the per-frame rebuild and the
    // per-frame int[] allocations (Section 4.3; P1-10). The arrays are immutable
    // once built, so returning references to concurrent callers is safe.
    private static readonly object MapLock = new();
    private static int _cachedSrcWidth = -1;
    private static int _cachedSrcHeight;
    private static int _cachedSrcStride;
    private static int _cachedDstWidth;
    private static int _cachedDstHeight;
    private static int[]? _cachedXMap;
    private static int[]? _cachedYMap;

    /// <summary>
    /// Number of bytes required for an NV12 buffer of the given size.
    /// </summary>
    public static int Nv12Size(int width, int height) => width * height + (width * height / 2);

    /// <summary>
    /// Converts a contiguous BGRA32 frame into an NV12 buffer.
    /// When the destination size differs from the source size the image is
    /// down-scaled (nearest-neighbour luma, 2x2 averaged chroma), which lets the
    /// stream run at a lower resolution than the native screen resolution.
    /// </summary>
    public static void BgraToNv12(
        ReadOnlySpan<byte> bgra, int srcWidth, int srcHeight, int srcStride,
        Span<byte> nv12, int dstWidth, int dstHeight)
    {
        dstWidth &= ~1;
        dstHeight &= ~1;
        if (dstWidth <= 0 || dstHeight <= 0)
        {
            return;
        }

        var (xMap, yMap) = GetMaps(srcWidth, srcHeight, srcStride, dstWidth, dstHeight);
        ConvertLumaSpan(bgra, nv12, xMap, yMap, dstWidth, dstHeight);
        ConvertChromaSpan(bgra, nv12, xMap, yMap, dstWidth, dstHeight);
    }

    /// <summary>
    /// Array overload used by the encode hot path so luma/chroma rows can run
    /// in parallel on 720p+ frames without copying the buffers.
    /// </summary>
    public static void BgraToNv12(
        byte[] bgra, int srcWidth, int srcHeight, int srcStride,
        byte[] nv12, int dstWidth, int dstHeight)
    {
        dstWidth &= ~1;
        dstHeight &= ~1;
        if (dstWidth <= 0 || dstHeight <= 0)
        {
            return;
        }

        var (xMap, yMap) = GetMaps(srcWidth, srcHeight, srcStride, dstWidth, dstHeight);
        var parallel = dstHeight >= ParallelHeightThreshold;
        ConvertLuma(bgra, 0, nv12, 0, xMap, yMap, dstWidth, dstHeight, parallel);
        ConvertChroma(bgra, 0, nv12, 0, xMap, yMap, dstWidth, dstHeight, parallel);
    }

    /// <summary>
    /// Converts a contiguous NV12 frame into a BGRA32 buffer (stride = width * 4).
    /// </summary>
    public static void Nv12ToBgra(ReadOnlySpan<byte> nv12, int width, int height, Span<byte> bgra)
    {
        ConvertNv12ToBgraSpan(nv12, bgra, width, height);
    }

    /// <summary>
    /// Array overload used by the decode hot path for parallel row conversion.
    /// </summary>
    public static void Nv12ToBgra(byte[] nv12, int width, int height, byte[] bgra)
    {
        var parallel = height >= ParallelHeightThreshold;
        ConvertNv12ToBgra(nv12, 0, bgra, 0, width, height, parallel);
    }

    private static void ConvertLumaSpan(
        ReadOnlySpan<byte> bgra, Span<byte> nv12, int[] xMap, int[] yMap, int dstWidth, int dstHeight)
    {
        var yIndex = 0;
        for (var dy = 0; dy < dstHeight; dy++)
        {
            var srcRow = yMap[dy] + 2;
            for (var dx = 0; dx < dstWidth; dx++)
            {
                var p = srcRow + xMap[dx];
                var b = bgra[p - 2];
                var g = bgra[p - 1];
                var r = bgra[p];
                nv12[yIndex++] = (byte)Clamp(((47 * r + 157 * g + 16 * b + 128) >> 8) + 16);
            }
        }
    }

    private static void ConvertChromaSpan(
        ReadOnlySpan<byte> bgra, Span<byte> nv12, int[] xMap, int[] yMap, int dstWidth, int dstHeight)
    {
        var uvIndex = dstWidth * dstHeight;
        for (var dy = 0; dy < dstHeight; dy += 2)
        {
            var row0 = yMap[dy] + 2;
            var row1 = yMap[dy + 1] + 2;
            for (var dx = 0; dx < dstWidth; dx += 2)
            {
                WriteChromaPair(bgra, row0, row1, xMap[dx], xMap[dx + 1], nv12, ref uvIndex);
            }
        }
    }

    private static void ConvertNv12ToBgraSpan(ReadOnlySpan<byte> nv12, Span<byte> bgra, int width, int height)
    {
        var yPlaneSize = width * height;
        for (var y = 0; y < height; y++)
        {
            var yRow = y * width;
            var uvRow = yPlaneSize + (y >> 1) * width;
            var dstRow = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                WriteBgraPixel(nv12[yRow + x], nv12[uvRow + (x & ~1)], nv12[uvRow + (x & ~1) + 1], bgra, dstRow + x * 4);
            }
        }
    }

    private static void ConvertLuma(
        byte[] bgra, int bgraOffset, byte[] nv12, int nv12Offset,
        int[] xMap, int[] yMap, int dstWidth, int dstHeight, bool parallel)
    {
        void Row(int dy)
        {
            var srcRow = bgraOffset + yMap[dy] + 2;
            var yIndex = nv12Offset + dy * dstWidth;
            for (var dx = 0; dx < dstWidth; dx++)
            {
                var p = srcRow + xMap[dx];
                var b = bgra[p - 2];
                var g = bgra[p - 1];
                var r = bgra[p];
                nv12[yIndex++] = (byte)Clamp(((47 * r + 157 * g + 16 * b + 128) >> 8) + 16);
            }
        }

        if (parallel)
        {
            Parallel.For(0, dstHeight, Row);
        }
        else
        {
            for (var dy = 0; dy < dstHeight; dy++)
            {
                Row(dy);
            }
        }
    }

    private static void ConvertChroma(
        byte[] bgra, int bgraOffset, byte[] nv12, int nv12Offset,
        int[] xMap, int[] yMap, int dstWidth, int dstHeight, bool parallel)
    {
        var yPlaneSize = dstWidth * dstHeight;

        void PairRow(int pair)
        {
            var dy = pair * 2;
            var row0 = bgraOffset + yMap[dy] + 2;
            var row1 = bgraOffset + yMap[dy + 1] + 2;
            var uvIndex = nv12Offset + yPlaneSize + pair * dstWidth;
            for (var dx = 0; dx < dstWidth; dx += 2)
            {
                WriteChromaPair(bgra, row0, row1, xMap[dx], xMap[dx + 1], nv12, ref uvIndex);
            }
        }

        var pairCount = dstHeight / 2;
        if (parallel)
        {
            Parallel.For(0, pairCount, PairRow);
        }
        else
        {
            for (var pair = 0; pair < pairCount; pair++)
            {
                PairRow(pair);
            }
        }
    }

    private static void ConvertNv12ToBgra(
        byte[] nv12, int nv12Offset, byte[] bgra, int bgraOffset, int width, int height, bool parallel)
    {
        var yPlaneSize = width * height;

        void Row(int y)
        {
            var yRow = nv12Offset + y * width;
            var uvRow = nv12Offset + yPlaneSize + (y >> 1) * width;
            var dstRow = bgraOffset + y * width * 4;
            for (var x = 0; x < width; x++)
            {
                WriteBgraPixel(nv12[yRow + x], nv12[uvRow + (x & ~1)], nv12[uvRow + (x & ~1) + 1], bgra, dstRow + x * 4);
            }
        }

        if (parallel)
        {
            Parallel.For(0, height, Row);
        }
        else
        {
            for (var y = 0; y < height; y++)
            {
                Row(y);
            }
        }
    }

    private static void WriteChromaPair(
        ReadOnlySpan<byte> bgra, int row0, int row1, int x0, int x1, Span<byte> nv12, ref int uvIndex)
    {
        var p00 = row0 + x0;
        var p01 = row0 + x1;
        var p10 = row1 + x0;
        var p11 = row1 + x1;

        var sumB = bgra[p00 - 2] + bgra[p01 - 2] + bgra[p10 - 2] + bgra[p11 - 2];
        var sumG = bgra[p00 - 1] + bgra[p01 - 1] + bgra[p10 - 1] + bgra[p11 - 1];
        var sumR = bgra[p00] + bgra[p01] + bgra[p10] + bgra[p11];

        var r = sumR >> 2;
        var g = sumG >> 2;
        var b = sumB >> 2;

        nv12[uvIndex++] = (byte)Clamp(((-26 * r - 87 * g + 112 * b + 128) >> 8) + 128);
        nv12[uvIndex++] = (byte)Clamp(((112 * r - 102 * g - 10 * b + 128) >> 8) + 128);
    }

    private static void WriteBgraPixel(int y, int u, int v, Span<byte> bgra, int p)
    {
        var c = y - 16;
        u -= 128;
        v -= 128;
        var luma = 298 * c;
        bgra[p] = (byte)Clamp((luma + 541 * u + 128) >> 8);
        bgra[p + 1] = (byte)Clamp((luma - 55 * u - 136 * v + 128) >> 8);
        bgra[p + 2] = (byte)Clamp((luma + 459 * v + 128) >> 8);
        bgra[p + 3] = 255;
    }

    private static int Clamp(int value) => value < 0 ? 0 : (value > 255 ? 255 : value);

    private static (int[] XMap, int[] YMap) GetMaps(
        int srcWidth, int srcHeight, int srcStride, int dstWidth, int dstHeight)
    {
        lock (MapLock)
        {
            if (_cachedXMap is not null && _cachedYMap is not null &&
                _cachedSrcWidth == srcWidth && _cachedSrcHeight == srcHeight &&
                _cachedSrcStride == srcStride &&
                _cachedDstWidth == dstWidth && _cachedDstHeight == dstHeight)
            {
                return (_cachedXMap, _cachedYMap);
            }

            var xMap = new int[dstWidth];
            for (var dx = 0; dx < dstWidth; dx++)
            {
                xMap[dx] = (int)((long)dx * srcWidth / dstWidth) * 4;
            }

            var yMap = new int[dstHeight];
            for (var dy = 0; dy < dstHeight; dy++)
            {
                yMap[dy] = (int)((long)dy * srcHeight / dstHeight) * srcStride;
            }

            _cachedSrcWidth = srcWidth;
            _cachedSrcHeight = srcHeight;
            _cachedSrcStride = srcStride;
            _cachedDstWidth = dstWidth;
            _cachedDstHeight = dstHeight;
            _cachedXMap = xMap;
            _cachedYMap = yMap;

            return (xMap, yMap);
        }
    }
}
