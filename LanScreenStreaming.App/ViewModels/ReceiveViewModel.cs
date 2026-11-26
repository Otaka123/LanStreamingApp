using System.Diagnostics;
using System.Threading;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using LanScreenStreaming.Core.Client;
using LanScreenStreaming.Core.Diagnostics;
using LanScreenStreaming.Core.Protocol;
using LanScreenStreaming.Core.Services;
using LanScreenStreaming.Core.Security;
using LanScreenStreaming.Core.Decoding;
using LanScreenStreaming.Core.Encoding;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows;

namespace LanScreenStreaming.App.ViewModels;

/// <summary>
/// ViewModel for receive mode (receiving screen stream from broadcaster).
/// Implements Requirements 11.1-11.2, 26.1-26.4
/// </summary>
public partial class ReceiveViewModel : ObservableObject
{
    private readonly StreamClient _streamClient;
    private readonly ValidationService _validationService;
    private readonly SettingsService _settingsService;
    private readonly ILogger<ReceiveViewModel> _logger;
    private readonly IVideoDecoder _videoDecoder;
    private readonly StreamingMetrics _metrics;
    private bool _decoderInitialized = false;

    // Bounded access-unit queue: absorbs brief decode/UI jitter (especially at 60 fps)
    // without breaking the H.264 GOP, while still capping latency and resetting to
    // an IDR if the viewer falls too far behind.
    private const int MaxPendingAus = 6;
    private readonly object _latestAuLock = new();
    private readonly object _decoderLock = new();
    private readonly AutoResetEvent _auReady = new(false);
    private readonly CancellationTokenSource _decodeCts = new();
    private readonly Queue<EncodedFrame> _pendingAus = new();
    private int _blitBusy;
    private volatile bool _waitingForKeyframe = true;
    private byte[] _displayScratch = Array.Empty<byte>();

    // Timestamp of the last metrics refresh, so rates are sampled once per second
    // rather than once per frame (Section 4.10).
    private long _lastMetricsRefresh;

    // Reused render target to avoid allocating a large WriteableBitmap per frame.
    private WriteableBitmap? _writeableBitmap;
    private int _bitmapWidth;
    private int _bitmapHeight;

    [ObservableProperty]
    private string _broadcasterIp = string.Empty;

    [ObservableProperty]
    private int _port = 9876;

    [ObservableProperty]
    private string _pin = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(PauseStreamCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeStreamCommand))]
    private bool _isConnected = false;

    [ObservableProperty]
    private ConnectionState _connectionState = ConnectionState.Disconnected;

    [ObservableProperty]
    private BitmapSource? _currentFrame;

    [ObservableProperty]
    private double _latency = 0;

    [ObservableProperty]
    private double _framerate = 0;

    [ObservableProperty]
    private bool _isFullscreen = false;

    [ObservableProperty]
    private string _statusMessage = "Ready to connect";

    [ObservableProperty]
    private string _reconnectCountdown = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(PauseStreamCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeStreamCommand))]
    private bool _isBusy = false;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(PauseStreamCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeStreamCommand))]
    private bool _isPaused = false;

    // ----- Diagnostics (Section 4.10) -------------------------------------

    [ObservableProperty]
    private double _receiveFps;

    [ObservableProperty]
    private double _decodeFps;

    [ObservableProperty]
    private double _decodeMs;

    [ObservableProperty]
    private double _displayFps;

    [ObservableProperty]
    private long _packetsLost;

    [ObservableProperty]
    private long _packetsReordered;

    [ObservableProperty]
    private long _packetsDuplicated;

    [ObservableProperty]
    private long _incompleteAccessUnits;

    [ObservableProperty]
    private int _bufferedPackets;

    [ObservableProperty]
    private long _transportErrors;

    [ObservableProperty]
    private long _reconnects;

    [ObservableProperty]
    private string _decoderInfo = "—";

    private CancellationTokenSource? _connectCts;
    private int _frameCount = 0;
    private DateTime _lastFrameTime = DateTime.MinValue;
    private DateTime _lastLatencyCheck = DateTime.MinValue;
    private long _totalLatency = 0;
    private int _latencySampleCount = 0;

    public ReceiveViewModel(
        StreamClient streamClient,
        ValidationService validationService,
        SettingsService settingsService,
        IVideoDecoder videoDecoder,
        StreamingMetrics metrics,
        ILogger<ReceiveViewModel> logger,
        ITlsTrustStore? tlsTrustStore = null)
    {
        _streamClient = streamClient ?? throw new ArgumentNullException(nameof(streamClient));
        _streamClient.TlsTrustStore = tlsTrustStore;
        _validationService = validationService ?? throw new ArgumentNullException(nameof(validationService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _videoDecoder = videoDecoder ?? throw new ArgumentNullException(nameof(videoDecoder));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Subscribe to stream client events
        _streamClient.FrameReceived += OnFrameReceived;
        _streamClient.ConnectionStateChanged += OnConnectionStateChanged;
        _streamClient.Disconnected += OnDisconnected;
        _streamClient.StreamConfigReceived += OnStreamConfigReceived;

        _ = Task.Run(() => DecodeLoopAsync(_decodeCts.Token));
        _ = InitializeAsync();
    }

    /// <summary>
    /// Initializes the view model with saved settings.
    /// </summary>
    private async Task InitializeAsync()
    {
        try
        {
            // Load saved settings
            var settings = await _settingsService.LoadSettingsAsync();
            if (settings.Receive != null)
            {
                BroadcasterIp = settings.Receive.LastBroadcasterIp ?? string.Empty;
                Port = settings.Receive.LastBroadcasterPort;
            }

            _logger.LogInformation("ReceiveViewModel initialized");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize ReceiveViewModel");
            StatusMessage = "Failed to initialize";
        }
    }

    /// <summary>
    /// Connects to the broadcaster.
    /// Implements Requirements 11.2-11.5
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        try
        {
            IsBusy = true;
            _connectCts?.Dispose();
            _connectCts = new CancellationTokenSource();
            var cancellationToken = _connectCts.Token;

            _logger.LogInformation("ConnectAsync called");
            StatusMessage = "Validating settings...";

            // Validate IP address
            _logger.LogInformation("Validating IP address: {Ip}", BroadcasterIp);
            if (!_validationService.ValidateIpAddress(BroadcasterIp, out var ipError))
            {
                _logger.LogWarning("IP validation failed: {Error}", ipError);
                StatusMessage = ipError;
                return;
            }

            // Validate port
            _logger.LogInformation("Validating port: {Port}", Port);
            if (!_validationService.ValidatePort(Port, out var portError))
            {
                _logger.LogWarning("Port validation failed: {Error}", portError);
                StatusMessage = portError;
                return;
            }

            StatusMessage = "Checking network reachability...";
            _logger.LogInformation("Checking network reachability to {Ip}:{Port}", BroadcasterIp, Port);
            var (isReachable, reachabilityError) = await _validationService.ValidateNetworkReachabilityAsync(BroadcasterIp, Port);
            if (!isReachable)
            {
                _logger.LogWarning("Network not reachable: {Error}", reachabilityError);
                StatusMessage = reachabilityError;
                return;
            }

            StatusMessage = "Connecting to broadcaster...";
            _logger.LogInformation("Connecting to broadcaster at {Ip}:{Port} with PIN: {HasPin}", BroadcasterIp, Port, string.IsNullOrEmpty(Pin) ? "no" : "yes");

            // Connect to broadcaster
            await _streamClient.ConnectAsync(BroadcasterIp, Port, Pin, cancellationToken);

            // Save settings
            var settings = await _settingsService.LoadSettingsAsync();
            if (settings.Receive != null)
            {
                settings.Receive.LastBroadcasterIp = BroadcasterIp;
                settings.Receive.LastBroadcasterPort = Port;
                await _settingsService.SaveSettingsAsync(settings);
            }

            _logger.LogInformation("Connected to broadcaster at {Ip}:{Port}", BroadcasterIp, Port);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Connection attempt cancelled");
            StatusMessage = "Connection cancelled";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to broadcaster");
            StatusMessage = $"Failed to connect: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Determines if Connect can execute.
    /// </summary>
    private bool CanConnect() => !IsConnected && !IsBusy;

    /// <summary>
    /// Disconnects from the broadcaster.
    /// Implements Requirements 24.3
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        try
        {
            IsBusy = true;

            // Cancel any in-flight connection attempt
            _connectCts?.Cancel();

            StatusMessage = "Disconnecting...";
            await _streamClient.DisconnectAsync("User disconnected");

            IsConnected = false;
            IsPaused = false;
            CurrentFrame = null;
            _writeableBitmap = null;
            _bitmapWidth = 0;
            _bitmapHeight = 0;
            _waitingForKeyframe = true;
            Latency = 0;
            Framerate = 0;
            StatusMessage = "Disconnected";

            DrainLatestAccessUnit();
            ResetDecoder();

            _logger.LogInformation("Disconnected from broadcaster");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to disconnect");
            StatusMessage = $"Failed to disconnect: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            ConnectCommand.NotifyCanExecuteChanged();
            DisconnectCommand.NotifyCanExecuteChanged();
            PauseStreamCommand.NotifyCanExecuteChanged();
            ResumeStreamCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>
    /// Determines if Disconnect or Cancel can execute.
    /// Available whenever connected or when a connection attempt is in progress.
    /// </summary>
    private bool CanDisconnect() => IsConnected || IsBusy;

    /// <summary>
    /// Pauses streaming playback on the receiver.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanPauseStream))]
    private void PauseStream()
    {
        if (!IsConnected || IsPaused) return;
        IsPaused = true;
        StatusMessage = "Stream paused";
        _logger.LogInformation("Receiver paused stream playback");
    }

    private bool CanPauseStream() => IsConnected && !IsPaused && !IsBusy;

    /// <summary>
    /// Resumes streaming playback and requests a fresh keyframe.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanResumeStream))]
    private void ResumeStream()
    {
        if (!IsConnected || !IsPaused) return;
        IsPaused = false;
        _waitingForKeyframe = true;
        _streamClient.RequestKeyframeRecovery();
        StatusMessage = "Streaming";
        _logger.LogInformation("Receiver resumed stream playback");
    }

    private bool CanResumeStream() => IsConnected && IsPaused && !IsBusy;

    private void OnStreamConfigReceived(object? sender, StreamConfigPacket config)
    {
        _ = PreInitializeDecoderAndDisplayAsync(config);
    }

    /// <summary>
    /// Pre-warms the video decoder and pre-allocates the render target during handshake,
    /// so the very first frame can be decoded and displayed without startup hesitation.
    /// </summary>
    private async Task PreInitializeDecoderAndDisplayAsync(StreamConfigPacket config)
    {
        try
        {
            var width = config.Width;
            var height = config.Height;
            var fps = config.Framerate;

            lock (_decoderLock)
            {
                if (!_decoderInitialized)
                {
                    _videoDecoder.InitializeAsync(width, height, fps, true).GetAwaiter().GetResult();
                    _decoderInitialized = true;
                    DecoderInfo = _videoDecoder.DecoderIdentity;
                    _logger.LogInformation("Pre-initialized video decoder: {Width}x{Height} @ {Fps}fps, {Decoder}",
                        width, height, fps, DecoderInfo);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during decoder pre-initialization; will fall back to per-frame init");
        }
    }

    /// <summary>
    /// Toggles fullscreen mode.
    /// Implements Requirements 12.1-12.5
    /// </summary>
    [RelayCommand]
    private void ToggleFullscreen()
    {
        IsFullscreen = !IsFullscreen;
        _logger.LogInformation("Fullscreen mode: {IsFullscreen}", IsFullscreen);
    }

    /// <summary>
    /// Enqueues the newest access unit. A small bounded queue absorbs brief
    /// decode/UI jitter (e.g. at 60 fps) without breaking the GOP; if the viewer
    /// falls further behind, pending P-frames are discarded and we wait for an IDR.
    /// </summary>
    private void OnFrameReceived(object? sender, VideoFrameReceivedEventArgs e)
    {
        if (IsPaused)
        {
            return;
        }

        var accessUnit = e.AccessUnit;
        if (accessUnit.IsKeyframe)
        {
            _waitingForKeyframe = false;
        }
        else if (_waitingForKeyframe)
        {
            _streamClient.RequestKeyframeRecovery();
            RefreshMetricsIfDue();
            return;
        }

        lock (_latestAuLock)
        {
            if (accessUnit.IsKeyframe)
            {
                // Jump straight to the latest keyframe so stale pre-IDR frames are skipped.
                _pendingAus.Clear();
                _pendingAus.Enqueue(accessUnit);
            }
            else if (_pendingAus.Count >= MaxPendingAus)
            {
                _pendingAus.Clear();
                _waitingForKeyframe = true;
            }
            else
            {
                _pendingAus.Enqueue(accessUnit);
            }
        }

        if (_waitingForKeyframe && !accessUnit.IsKeyframe)
        {
            _streamClient.RequestKeyframeRecovery();
            return;
        }

        _auReady.Set();
    }

    private async Task DecodeLoopAsync(CancellationToken cancellationToken)
    {
        var waitHandles = new[] { _auReady, cancellationToken.WaitHandle };

        while (!cancellationToken.IsCancellationRequested)
        {
            WaitHandle.WaitAny(waitHandles);
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            EncodedFrame? accessUnit;
            lock (_latestAuLock)
            {
                _pendingAus.TryDequeue(out accessUnit);
                if (_pendingAus.Count > 0)
                {
                    _auReady.Set();
                }
            }

            if (accessUnit == null)
            {
                continue;
            }

            if (_waitingForKeyframe && !accessUnit.IsKeyframe)
            {
                _streamClient.RequestKeyframeRecovery();
                continue;
            }

            var receivedAt = Stopwatch.GetTimestamp();
            try
            {
                await DecodeAndPresentAsync(accessUnit, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _waitingForKeyframe = true;
                _logger.LogError(ex, "Failed to decode frame #{FrameNumber}", accessUnit.FrameNumber);
            }
            finally
            {
                RecordViewerStats(receivedAt);
            }
        }
    }

    private async Task DecodeAndPresentAsync(EncodedFrame accessUnit, CancellationToken cancellationToken)
    {
        lock (_decoderLock)
        {
            if (!_decoderInitialized)
            {
                var config = _streamClient.StreamConfig;
                var width = config?.Width ?? 1280;
                var height = config?.Height ?? 720;
                var fps = config?.Framerate ?? 24;

                _videoDecoder.InitializeAsync(width, height, fps, true).GetAwaiter().GetResult();
                _decoderInitialized = true;
                DecoderInfo = _videoDecoder.DecoderIdentity;
                _logger.LogInformation("Video decoder initialized: {Width}x{Height} @ {Fps}fps, {Decoder}",
                    width, height, fps, DecoderInfo);
            }
        }

        var decodeStart = Stopwatch.GetTimestamp();
        var decodedFrame = await _videoDecoder.DecodeAsync(accessUnit.Data, cancellationToken).ConfigureAwait(false);
        _metrics.RecordDecoded(Stopwatch.GetTimestamp() - decodeStart);

        if (decodedFrame?.RawData == null)
        {
            return;
        }

        var rawData = decodedFrame.RawData;
        var frameWidth = decodedFrame.Width;
        var frameHeight = decodedFrame.Height;
        var byteCount = frameWidth * frameHeight * 4;
        _waitingForKeyframe = false;

        // Acquire the display gate BEFORE touching the shared scratch buffer:
        // the queued WritePixels blit reads _displayScratch on the UI thread, so
        // copying into it while a blit is still pending would tear the image.
        if (Interlocked.CompareExchange(ref _blitBusy, 1, 0) != 0)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            Volatile.Write(ref _blitBusy, 0);
            return;
        }

        if (_displayScratch.Length != byteCount)
        {
            _displayScratch = new byte[byteCount];
        }

        Buffer.BlockCopy(rawData, 0, _displayScratch, 0, byteCount);
        var pixels = _displayScratch;

        await dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (_writeableBitmap == null || _bitmapWidth != frameWidth || _bitmapHeight != frameHeight)
                {
                    _writeableBitmap = new WriteableBitmap(frameWidth, frameHeight, 96, 96, PixelFormats.Bgra32, null);
                    _bitmapWidth = frameWidth;
                    _bitmapHeight = frameHeight;
                    CurrentFrame = _writeableBitmap;
                }

                _writeableBitmap.WritePixels(new Int32Rect(0, 0, frameWidth, frameHeight), pixels, frameWidth * 4, 0, 0);
                _metrics.RecordDisplayed();
            }
            finally
            {
                Volatile.Write(ref _blitBusy, 0);
            }
        }, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void RecordViewerStats(long receivedAt)
    {
        _frameCount++;
        var now = DateTime.UtcNow;

        if (_lastFrameTime == DateTime.MinValue)
        {
            _lastFrameTime = now;
        }
        else if ((now - _lastFrameTime).TotalSeconds >= 1)
        {
            Framerate = _frameCount / (now - _lastFrameTime).TotalSeconds;
            _frameCount = 0;
            _lastFrameTime = now;
        }

        var pipelineMs = (Stopwatch.GetTimestamp() - receivedAt) * 1000.0 / Stopwatch.Frequency;
        _metrics.RecordPipelineLatency((long)(pipelineMs * Stopwatch.Frequency / 1000.0));
        _totalLatency += (long)pipelineMs;
        _latencySampleCount++;

        if ((now - _lastLatencyCheck).TotalSeconds >= 1)
        {
            Latency = _totalLatency / (double)_latencySampleCount;
            _totalLatency = 0;
            _latencySampleCount = 0;
            _lastLatencyCheck = now;
        }

        RefreshMetricsIfDue();
    }

    private void DrainLatestAccessUnit()
    {
        lock (_latestAuLock)
        {
            _pendingAus.Clear();
        }
    }

    /// <summary>
    /// Samples the receive-side metrics once per second and publishes them to the
    /// view (Section 4.10). Rates must be sampled regularly to stay meaningful.
    /// </summary>
    private void RefreshMetricsIfDue()
    {
        var now = Stopwatch.GetTimestamp();
        if (now - _lastMetricsRefresh < Stopwatch.Frequency)
        {
            return;
        }

        _lastMetricsRefresh = now;

        ReceiveFps = _metrics.ReceiveFps.Sample();
        DecodeFps = _metrics.DecodeFps.Sample();
        DecodeMs = _metrics.DecodeDuration.AverageMilliseconds;
        DisplayFps = _metrics.DisplayFps.Sample();
        PacketsLost = _metrics.PacketsLost;
        PacketsReordered = _metrics.PacketsReordered;
        PacketsDuplicated = _metrics.PacketsDuplicated;
        IncompleteAccessUnits = _metrics.IncompleteAccessUnits;
        BufferedPackets = _streamClient.MediaBufferedPackets;
        TransportErrors = _metrics.TransportErrors;
        Reconnects = _metrics.Reconnects;
    }

    /// <summary>
    /// Handles connection state changed event.
    /// Implements Requirements 10.6, 23.2-23.3
    /// </summary>
    private void OnConnectionStateChanged(object? sender, ConnectionStateChangedEventArgs e)
    {
        ConnectionState = e.NewState;
        
        switch (e.NewState)
        {
            case ConnectionState.Connecting:
                StatusMessage = "Connecting...";
                break;
            case ConnectionState.Handshaking:
                StatusMessage = "Handshaking...";
                break;
            case ConnectionState.Authenticating:
                StatusMessage = "Authenticating...";
                break;
            case ConnectionState.Streaming:
                IsConnected = true;
                IsBusy = false;
                StatusMessage = "Streaming";
                break;
            case ConnectionState.Degraded:
                StatusMessage = "Connection degraded";
                break;
            case ConnectionState.Reconnecting:
                IsConnected = false;
                IsPaused = false;
                IsBusy = false;
                UpdateReconnectCountdown();
                break;
            case ConnectionState.Error:
                IsConnected = false;
                IsPaused = false;
                IsBusy = false;
                StatusMessage = $"Error: {e.Reason}";
                break;
            case ConnectionState.Disconnected:
                IsConnected = false;
                IsPaused = false;
                IsBusy = false;
                StatusMessage = "Disconnected";
                break;
        }

        // Always notify commands so buttons reflect the latest state.
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        PauseStreamCommand.NotifyCanExecuteChanged();
        ResumeStreamCommand.NotifyCanExecuteChanged();

        _logger.LogInformation("Connection state changed: {PreviousState} -> {NewState}", e.PreviousState, e.NewState);
    }

    /// <summary>
    /// Updates the reconnection countdown display.
    /// </summary>
    private void UpdateReconnectCountdown()
    {
        if (ConnectionState == ConnectionState.Reconnecting)
        {
            ReconnectCountdown = $"Reconnecting in {_streamClient.ReconnectBackoffSeconds} seconds...";
            
            // Update countdown every second
            Task.Run(async () =>
            {
                while (ConnectionState == ConnectionState.Reconnecting && !_streamClient.IsConnected)
                {
                    await Task.Delay(1000);
                    if (ConnectionState == ConnectionState.Reconnecting)
                    {
                        ReconnectCountdown = $"Reconnecting in {_streamClient.ReconnectBackoffSeconds} seconds...";
                    }
                }
                
                if (_streamClient.IsConnected)
                {
                    ReconnectCountdown = string.Empty;
                }
            });
        }
        else
        {
            ReconnectCountdown = string.Empty;
        }
    }

    /// <summary>
    /// Handles disconnected event.
    /// Performs the same cleanup as a manual disconnect so that a subsequent
    /// reconnection rebuilds the render target and the decoder from scratch.
    /// Also resets IsBusy so the Connect button is re-enabled after a
    /// server-initiated disconnect or cancellation.
    /// </summary>
    private void OnDisconnected(object? sender, DisconnectedEventArgs e)
    {
        IsConnected = false;
        IsPaused = false;
        IsBusy = false;
        CurrentFrame = null;

        // Drop the render target as well: if it survives while CurrentFrame is nulled,
        // the next frame skips the "recreate + reassign CurrentFrame" branch and the
        // image control would never get a bitmap again (blank/black preview).
        _writeableBitmap = null;
        _bitmapWidth = 0;
        _bitmapHeight = 0;
        _waitingForKeyframe = true;
        Latency = 0;
        Framerate = 0;
        DecoderInfo = "—";

        DrainLatestAccessUnit();
        ResetDecoder();

        // Notify the command system that CanExecute has changed for all controls,
        // ensuring buttons reflect the new state immediately.
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        PauseStreamCommand.NotifyCanExecuteChanged();
        ResumeStreamCommand.NotifyCanExecuteChanged();

        StatusMessage = $"Disconnected: {e.Reason}";
        _logger.LogInformation("Disconnected: {Reason}", e.Reason);
    }

    /// <summary>
    /// Cancels all receive operations without blocking the caller.
    /// Used when the application is closing so the window closes immediately.
    /// </summary>
    public void Shutdown()
    {
        try
        {
            _connectCts?.Cancel();
            _decodeCts.Cancel();
            _auReady.Set();

            _streamClient.StreamConfigReceived -= OnStreamConfigReceived;

            if (_streamClient.ConnectionState != ConnectionState.Disconnected)
            {
                _ = _streamClient.DisconnectAsync("Application closing");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during receive shutdown");
        }
    }

    private void ResetDecoder()
    {
        lock (_decoderLock)
        {
            if (!_decoderInitialized)
            {
                return;
            }

            _videoDecoder?.Dispose();
            _decoderInitialized = false;
        }
    }
}
