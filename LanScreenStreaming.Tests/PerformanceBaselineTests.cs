using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using LanScreenStreaming.Core.Capture;
using LanScreenStreaming.Core.Decoding;
using LanScreenStreaming.Core.Encoding;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Repeatable performance baseline for the headless-computable stages of the
/// pipeline: BGRA&lt;-&gt;NV12 conversion and H.264 encode/decode throughput.
///
/// These measurements intentionally do NOT include screen capture or the UI
/// dispatcher (which cannot run headless). Results are written to
/// <c>%TEMP%\lss_baseline.txt</c> and to the test output so a baseline can be
/// recorded and compared before/after optimizations.
///
/// Marked with the "Performance" trait so it can be filtered:
///   dotnet test --filter "Category=Performance"
/// </summary>
[Trait("Category", "Performance")]
public class PerformanceBaselineTests
{
    private readonly ITestOutputHelper _output;

    public PerformanceBaselineTests(ITestOutputHelper output) => _output = output;

    private static readonly string ResultsPath =
        Path.Combine(Path.GetTempPath(), "lss_baseline.txt");

    [Fact]
    public async Task Measure_Pipeline_Baseline()
    {
        var lines = new List<string>
        {
            $"# LAN Screen Streaming - Performance Baseline",
            $"# Captured (local time): {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            $"# OS: {RuntimeInformation.OSDescription}",
            $"# Runtime: {RuntimeInformation.FrameworkDescription}",
            $"# Logical processors: {Environment.ProcessorCount}",
            $"# Note: capture + UI dispatcher are NOT measured (headless). Conversion + MF codec only.",
            ""
        };

        // --- Pixel conversion throughput -------------------------------------
        foreach (var (w, h) in new[] { (1280, 720), (1920, 1080) })
        {
            var bgra = new byte[w * h * 4];
            var nv12 = new byte[YuvConverter.Nv12Size(w, h)];
            var decoded = new byte[w * h * 4];
            Random.Shared.NextBytes(bgra);

            const int conversionIterations = 30;

            var sw = Stopwatch.StartNew();
            for (var i = 0; i < conversionIterations; i++)
            {
                YuvConverter.BgraToNv12(bgra, w, h, w * 4, nv12, w, h);
            }
            sw.Stop();
            var bgraToNv12Ms = sw.Elapsed.TotalMilliseconds / conversionIterations;

            sw.Restart();
            for (var i = 0; i < conversionIterations; i++)
            {
                YuvConverter.Nv12ToBgra(nv12, w, h, decoded);
            }
            sw.Stop();
            var nv12ToBgraMs = sw.Elapsed.TotalMilliseconds / conversionIterations;

            lines.Add($"[convert] {w}x{h} BgraToNv12 = {bgraToNv12Ms:F2} ms/frame ({1000.0 / bgraToNv12Ms:F1} fps)");
            lines.Add($"[convert] {w}x{h} Nv12ToBgra = {nv12ToBgraMs:F2} ms/frame ({1000.0 / nv12ToBgraMs:F1} fps)");
        }
        lines.Add("");

        // --- H.264 encode throughput (software path, back-to-back) -----------
        foreach (var (w, h, fps, frames) in new[] { (1280, 720, 30, 120), (1920, 1080, 60, 90) })
        {
            var encodedFrames = new List<EncodedFrame>();
            var (msPerFrame, produced, bytes, keyframes, hw) =
                await MeasureEncodeAsync(w, h, fps, frames, useHardware: false, collect: encodedFrames);

            lines.Add($"[encode-sw] {w}x{h}@{fps}: {msPerFrame:F2} ms/frame ({1000.0 / msPerFrame:F1} fps) " +
                      $"produced={produced}/{frames} keyframes={keyframes} " +
                      $"bytes={bytes} (~{bytes * 8.0 / 1000.0 / (frames / (double)fps):F0} kbps) hw={hw}");

            // --- Decode throughput for the 720p stream only (keeps runtime bounded)
            if (h == 720 && encodedFrames.Count > 0)
            {
                var (decMs, decCount) = await MeasureDecodeAsync(w, h, fps, encodedFrames);
                lines.Add($"[decode-sw] {w}x{h}@{fps}: {decMs:F2} ms/frame ({1000.0 / decMs:F1} fps) decoded={decCount}");
            }
        }
        lines.Add("");

        // --- Hardware encode attempt (verifies whether hw is actually active)
        var (hwMs, hwProduced, _, _, hwActive) =
            await MeasureEncodeAsync(1920, 1080, 60, 60, useHardware: true, collect: null);
        lines.Add($"[encode-hw-attempt] 1920x1080@60: {hwMs:F2} ms/frame ({1000.0 / hwMs:F1} fps) " +
                  $"produced={hwProduced}/60 IsHardwareAccelerated={hwActive}");

        var report = string.Join(Environment.NewLine, lines);
        await File.WriteAllTextAsync(ResultsPath, report);

        foreach (var line in lines)
        {
            _output.WriteLine(line);
        }

        Assert.True(File.Exists(ResultsPath));
        Assert.True(File.ReadAllText(ResultsPath).Length > 0);
    }

    private static async Task<(double msPerFrame, int produced, long bytes, int keyframes, bool hw)>
        MeasureEncodeAsync(int w, int h, int fps, int frames, bool useHardware, List<EncodedFrame>? collect)
    {
        using var bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.FromArgb(40, 80, 120));
        }

        using var encoder = new MediaFoundationEncoder(NullLogger<MediaFoundationEncoder>.Instance);
        await encoder.InitializeAsync(w, h, fps, 8_000_000, useHardware);

        var captured = new CapturedFrame
        {
            Bitmap = bitmap,
            Width = w,
            Height = h,
            CaptureTimestamp = DateTime.UtcNow.Ticks
        };

        var produced = 0;
        var keyframes = 0;
        long bytes = 0;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < frames; i++)
        {
            // Move the content so the encoder sees changing frames.
            captured.CaptureTimestamp = DateTime.UtcNow.Ticks;
            captured.FrameNumber = i;
            var encoded = await encoder.EncodeAsync(captured);
            if (encoded != null && encoded.Data.Length > 0)
            {
                produced++;
                bytes += encoded.Data.Length;
                if (encoded.IsKeyframe) keyframes++;
                collect?.Add(encoded);
            }
        }
        sw.Stop();

        var denom = produced > 0 ? produced : frames;
        return (sw.Elapsed.TotalMilliseconds / denom, produced, bytes, keyframes, encoder.IsHardwareAccelerated);
    }

    private static async Task<(double msPerFrame, int decoded)> MeasureDecodeAsync(
        int w, int h, int fps, List<EncodedFrame> frames)
    {
        using var decoder = new MediaFoundationDecoder(NullLogger<MediaFoundationDecoder>.Instance);
        await decoder.InitializeAsync(w, h, fps, false);

        var decoded = 0;
        var sw = Stopwatch.StartNew();
        foreach (var frame in frames)
        {
            var result = await decoder.DecodeAsync(frame.Data);
            if (result?.RawData != null) decoded++;
        }
        sw.Stop();

        var denom = decoded > 0 ? decoded : frames.Count;
        return (sw.Elapsed.TotalMilliseconds / denom, decoded);
    }
}
