using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Drawing.Imaging;

namespace LanScreenStreaming.Core.Capture;

/// <summary>
/// Screen capturer implemented on top of the GDI desktop blit.
/// <para>
/// The frame is scaled down to the stream resolution directly inside the blit
/// (a single <c>StretchBlt</c> from the desktop DC), so the whole downstream
/// pipeline (bitmap allocation, pixel copy and BGRA-&gt;NV12 conversion) only ever
/// touches the stream-sized pixels instead of the monitor's native resolution.
/// Capturing at native resolution and scaling on the CPU afterwards was the main
/// cause of low frame rates and high latency.
/// </para>
/// </summary>
public class WgcCapturer : IScreenCapturer
{
    private readonly ILogger<WgcCapturer> _logger;
    private int _targetFps;
    private int _outputWidth;
    private int _outputHeight;
    private long _frameNumber;
    private bool _isCapturing;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private MonitorInfo _currentMonitor = null!;
    private readonly Bitmap?[] _bitmapPool = new Bitmap?[2];
    private readonly int[] _bitmapInUse = new int[2];

    public event Action<CapturedFrame>? FrameCaptured;

    public WgcCapturer(ILogger<WgcCapturer> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<List<MonitorInfo>> EnumerateMonitorsAsync()
    {
        var monitors = new List<MonitorInfo>();

        try
        {
            var index = 0;

            // Enumerate every attached display (works for single, dual and multi-monitor setups).
            MonitorEnumProc callback = (IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMonitor, ref mi))
                {
                    index++;
                    var isPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0;

                    monitors.Add(new MonitorInfo
                    {
                        DeviceName = mi.szDevice,
                        DisplayName = isPrimary ? $"Display {index} (Primary)" : $"Display {index}",
                        Width = mi.rcMonitor.Right - mi.rcMonitor.Left,
                        Height = mi.rcMonitor.Bottom - mi.rcMonitor.Top,
                        Left = mi.rcMonitor.Left,
                        Top = mi.rcMonitor.Top,
                        RefreshRate = 60,
                        IsPrimary = isPrimary
                    });
                }
                return true;
            };

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);

            // Fallback if the enumeration API returns nothing.
            if (monitors.Count == 0)
            {
                var screenWidth = GetSystemMetrics(0);
                var screenHeight = GetSystemMetrics(1);

                monitors.Add(new MonitorInfo
                {
                    DeviceName = "\\\\.\\DISPLAY1",
                    DisplayName = "Primary Display",
                    Width = screenWidth,
                    Height = screenHeight,
                    RefreshRate = 60,
                    IsPrimary = true,
                    Left = 0,
                    Top = 0
                });
            }

            _logger.LogInformation("Enumerated {Count} monitors", monitors.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enumerate monitors");
        }

        return Task.FromResult(monitors);
    }

    public async Task InitializeAsync(MonitorInfo monitor, int targetFps, int outputWidth, int outputHeight)
    {
        if (monitor == null)
            throw new ArgumentNullException(nameof(monitor));

        _currentMonitor = monitor;
        _targetFps = targetFps;
        _outputWidth = outputWidth > 0 ? outputWidth : monitor.Width;
        _outputHeight = outputHeight > 0 ? outputHeight : monitor.Height;
        _frameNumber = 0;
        ReleasePool();

        try
        {
            _logger.LogInformation("Initializing capturer for monitor {DeviceName} ({SrcWidth}x{SrcHeight}) at {Fps}fps, output {OutWidth}x{OutHeight}",
                monitor.DeviceName, monitor.Width, monitor.Height, targetFps, _outputWidth, _outputHeight);

            // Capture runs entirely on the GDI desktop blit (see CaptureScaled); no
            // D3D device is required. The previous version created one and never used
            // it, leaking a device on every session (P1-10).

            _logger.LogInformation("WgcCapturer initialized successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize WgcCapturer");
            throw;
        }
    }

    public async Task StartCaptureAsync()
    {
        try
        {
            _logger.LogInformation("Starting capture");
            _isCapturing = true;
            _cts = new CancellationTokenSource();

            // Start capture loop
            _captureTask = CaptureLoopAsync(_cts.Token);

            _logger.LogInformation("Capture started");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start capture");
            throw;
        }
    }

    public void SetTargetFps(int targetFps)
    {
        if (targetFps > 0)
        {
            Volatile.Write(ref _targetFps, targetFps);
        }
    }

    public async Task StopCaptureAsync()
    {
        try
        {
            _logger.LogInformation("Stopping capture");
            _isCapturing = false;
            _cts?.Cancel();

            if (_captureTask != null)
            {
                await _captureTask;
            }

            _logger.LogInformation("Capture stopped");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop capture");
        }
    }

    private async Task CaptureLoopAsync(CancellationToken cancellationToken)
    {
        var srcWidth = _currentMonitor.Width;
        var srcHeight = _currentMonitor.Height;
        var outWidth = _outputWidth;
        var outHeight = _outputHeight;

        // DC for the whole virtual desktop; StretchBlt reads the selected monitor
        // through its virtual-screen offset (multi-monitor aware).
        var screenDc = GetDC(IntPtr.Zero);

        try
        {
            while (!cancellationToken.IsCancellationRequested && _isCapturing)
            {
                try
                {
                    var start = Environment.TickCount64;

                    if (!TryAcquireBitmap(outWidth, outHeight, out var slot, out var bitmap))
                    {
                        // Both pooled frames are still with the encoder: skip this
                        // capture rather than allocating or blocking.
                        await Task.Delay(1, cancellationToken);
                        continue;
                    }

                    if (!CaptureScaled(bitmap, screenDc, srcWidth, srcHeight))
                    {
                        // StretchBlt refused (e.g. a secured desktop): fall back to a
                        // plain 1:1 copy so the stream keeps flowing.
                        using var fallbackGraphics = Graphics.FromImage(bitmap);
                        fallbackGraphics.CopyFromScreen(
                            _currentMonitor.Left, _currentMonitor.Top, 0, 0,
                            new Size(Math.Min(srcWidth, outWidth), Math.Min(srcHeight, outHeight)),
                            CopyPixelOperation.SourceCopy);
                    }

                    var capturedFrame = new CapturedFrame
                    {
                        Bitmap = bitmap,
                        Width = outWidth,
                        Height = outHeight,
                        CaptureTimestamp = DateTime.UtcNow.Ticks,
                        FrameNumber = Interlocked.Increment(ref _frameNumber),
                        ReturnToPool = () => ReleaseBitmap(slot)
                    };

                    var handler = FrameCaptured;
                    if (handler == null)
                    {
                        ReleaseBitmap(slot);
                    }
                    else
                    {
                        handler.Invoke(capturedFrame);
                    }

                    var fps = Math.Max(1, Volatile.Read(ref _targetFps));
                    var elapsed = Environment.TickCount64 - start;
                    var delayMs = (int)(1000 / fps) - (int)elapsed;
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs, cancellationToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in capture loop");
                }
            }
        }
        finally
        {
            if (screenDc != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    private bool TryAcquireBitmap(int width, int height, out int slot, out Bitmap bitmap)
    {
        for (var i = 0; i < _bitmapPool.Length; i++)
        {
            if (Interlocked.CompareExchange(ref _bitmapInUse[i], 1, 0) != 0)
            {
                continue;
            }

            var pooled = _bitmapPool[i];
            if (pooled == null || pooled.Width != width || pooled.Height != height)
            {
                pooled?.Dispose();
                pooled = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                _bitmapPool[i] = pooled;
            }

            slot = i;
            bitmap = pooled;
            return true;
        }

        slot = -1;
        bitmap = null!;
        return false;
    }

    private void ReleaseBitmap(int slot)
    {
        if ((uint)slot < (uint)_bitmapInUse.Length)
        {
            Interlocked.Exchange(ref _bitmapInUse[slot], 0);
        }
    }

    private void ReleasePool()
    {
        for (var i = 0; i < _bitmapPool.Length; i++)
        {
            _bitmapPool[i]?.Dispose();
            _bitmapPool[i] = null;
            _bitmapInUse[i] = 0;
        }
    }

    /// <summary>
    /// Blits the selected monitor into <paramref name="destination"/>, scaling the
    /// native monitor rectangle down to the bitmap's size in a single GDI operation.
    /// </summary>
    private bool CaptureScaled(Bitmap destination, IntPtr screenDc, int srcWidth, int srcHeight)
    {
        if (screenDc == IntPtr.Zero)
        {
            return false;
        }

        using var graphics = Graphics.FromImage(destination);
        var destDc = graphics.GetHdc();
        try
        {
            // COLORONCOLOR is much cheaper than HALFTONE and is enough for a live
            // desktop stream; quality filtering belongs in the encoder, not GDI.
            SetStretchBltMode(destDc, COLORONCOLOR);
            SetBrushOrgEx(destDc, 0, 0, IntPtr.Zero);

            return StretchBlt(
                destDc, 0, 0, destination.Width, destination.Height,
                screenDc, _currentMonitor.Left, _currentMonitor.Top, srcWidth, srcHeight,
                SRCCOPY);
        }
        finally
        {
            graphics.ReleaseHdc(destDc);
        }
    }

    public void Dispose()
    {
        _ = StopCaptureAsync();
        ReleasePool();
        _cts?.Dispose();
    }

    #region P/Invoke Declarations

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(
        IntPtr hdcDest, int xDest, int yDest, int widthDest, int heightDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int widthSrc, int heightSrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    private const uint SRCCOPY = 0x00CC0020;
    private const int COLORONCOLOR = 3;

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    private const uint MONITORINFOF_PRIMARY = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    #endregion
}
