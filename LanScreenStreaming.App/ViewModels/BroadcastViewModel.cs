using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using LanScreenStreaming.Core.Diagnostics;
using LanScreenStreaming.Core.Models;
using LanScreenStreaming.Core.Server;
using LanScreenStreaming.Core.Session;
using LanScreenStreaming.Core.Services;
using LanScreenStreaming.Core.Capture;
using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Protocol;

namespace LanScreenStreaming.App.ViewModels;

/// <summary>
/// ViewModel for broadcast mode (streaming screen to clients).
/// Implements Requirements 2.1-2.5, 4.1-4.3, 26.1-26.4
/// </summary>
public partial class BroadcastViewModel : ObservableObject
{
    private readonly StreamServer _streamServer;
    private readonly SessionManager _sessionManager;
    private readonly ValidationService _validationService;
    private readonly SettingsService _settingsService;
    private readonly ILogger<BroadcastViewModel> _logger;
    private readonly IScreenCapturer _screenCapturer;
    private readonly IVideoEncoder _videoEncoder;
    private readonly StreamingMetrics _metrics;
    private readonly object _latestFrameLock = new();
    private readonly AutoResetEvent _frameReady = new(false);
    private CapturedFrame? _latestFrame;
    private CancellationTokenSource? _broadcastCts;
    private Task? _broadcastTask;
    private Task? _encodeLoopTask;
    private long _frameNumber = 0;
    private int _slowEncodeSeconds;
    private long _lastDownshiftTicks;

    // Timestamp of the last metrics refresh, so rates are sampled once per second
    // rather than once per frame (Section 4.10).
    private long _lastMetricsRefresh;

    [ObservableProperty]
    private ObservableCollection<NetworkInterfaceInfo> _networkInterfaces = new();

    [ObservableProperty]
    private NetworkInterfaceInfo? _selectedNetworkInterface;

    [ObservableProperty]
    private ObservableCollection<MonitorInfoViewModel> _monitors = new();

    [ObservableProperty]
    private MonitorInfoViewModel? _selectedMonitor;

    [ObservableProperty]
    private int _port = 9876;

    [ObservableProperty]
    private string _pin = string.Empty;

    [ObservableProperty]
    private bool _requirePin = false;

    [ObservableProperty]
    private int _bitrate = 5; // Mbps

    [ObservableProperty]
    private int _framerate = 24;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(PauseBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeBroadcastCommand))]
    private bool _isBusy = false;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(PauseBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeBroadcastCommand))]
    private bool _isBroadcasting = false;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(PauseBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResumeBroadcastCommand))]
    private bool _isPaused = false;

    [ObservableProperty]
    private int _width = 1280;

    [ObservableProperty]
    private int _height = 720;

    /// <summary>
    /// Selectable stream resolutions. Capturing stays at the monitor's native size
    /// and the encoder down-scales to the chosen resolution.
    /// </summary>
    public ObservableCollection<ResolutionOption> Resolutions { get; } = new()
    {
        new ResolutionOption { DisplayName = "960 × 540 (smooth)", Width = 960, Height = 540 },
        new ResolutionOption { DisplayName = "1280 × 720 (HD)", Width = 1280, Height = 720 },
        new ResolutionOption { DisplayName = "1920 × 1080 (Full HD)", Width = 1920, Height = 1080 }
    };

    public ObservableCollection<QualityOption> QualityOptions { get; } = new()
    {
        new QualityOption(StreamingQualityProfile.Smooth),
        new QualityOption(StreamingQualityProfile.Balanced),
        new QualityOption(StreamingQualityProfile.Quality)
    };

    [ObservableProperty]
    private QualityOption? _selectedQuality;

    [ObservableProperty]
    private ResolutionOption? _selectedResolution;

    /// <summary>
    /// Selectable media transports. RTP/UDP is the LAN default; TCP remains a
    /// fallback for networks that block UDP.
    /// </summary>
    public ObservableCollection<TransportOption> TransportOptions { get; } = new()
    {
        new TransportOption { DisplayName = "RTP / UDP (LAN)", Mode = TransportMode.Rtp },
        new TransportOption { DisplayName = "TCP (fallback)", Mode = TransportMode.Tcp }
    };

    [ObservableProperty]
    private TransportOption? _selectedTransport;

    [ObservableProperty]
    private string _serverEndpoint = string.Empty;

    [ObservableProperty]
    private ObservableCollection<ClientInfoViewModel> _connectedClients = new();

    /// <summary>
    /// Selectable time-out durations (in minutes) offered by the "Time-out" button.
    /// </summary>
    public IReadOnlyList<int> TimeoutOptionsMinutes { get; } = new[] { 1, 5, 15, 30, 60 };

    [ObservableProperty]
    private string _statusMessage = "Ready to broadcast";

    // ----- Diagnostics (Section 4.10) -------------------------------------

    [ObservableProperty]
    private double _captureFps;

    [ObservableProperty]
    private double _processingFps;

    [ObservableProperty]
    private double _processingMs;

    [ObservableProperty]
    private double _encodeFps;

    [ObservableProperty]
    private double _encodeMs;

    [ObservableProperty]
    private double _encodedBitrateMbps;

    [ObservableProperty]
    private double _distributionFps;

    [ObservableProperty]
    private long _droppedRawFrames;

    [ObservableProperty]
    private long _senderDroppedAccessUnits;

    [ObservableProperty]
    private int _activeViewers;

    [ObservableProperty]
    private string _encoderInfo = "—";

    [ObservableProperty]
    private double _cpuPercent;

    [ObservableProperty]
    private double _memoryMb;

    public BroadcastViewModel(
        StreamServer streamServer,
        SessionManager sessionManager,
        ValidationService validationService,
        SettingsService settingsService,
        IScreenCapturer screenCapturer,
        IVideoEncoder videoEncoder,
        StreamingMetrics metrics,
        ILogger<BroadcastViewModel> logger)
    {
        _streamServer = streamServer ?? throw new ArgumentNullException(nameof(streamServer));
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _validationService = validationService ?? throw new ArgumentNullException(nameof(validationService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _screenCapturer = screenCapturer ?? throw new ArgumentNullException(nameof(screenCapturer));
        _videoEncoder = videoEncoder ?? throw new ArgumentNullException(nameof(videoEncoder));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Subscribe to session manager events
        _sessionManager.SessionAdded += OnSessionAdded;
        _sessionManager.SessionRemoved += OnSessionRemoved;
        _streamServer.ClientConnected += OnClientConnected;
        _streamServer.ClientDisconnected += OnClientDisconnected;
        _streamServer.ClientStreaming += OnClientStreaming;
        _streamServer.KeyframeRequired += OnKeyframeRequired;

        // Initialize
        _ = InitializeAsync();
    }

    /// <summary>
    /// Initializes the view model with network interfaces, monitors, and saved settings.
    /// </summary>
    private async Task InitializeAsync()
    {
        try
        {
            _logger.LogInformation("BroadcastViewModel InitializeAsync started");
            
            // Load network interfaces
            LoadNetworkInterfaces();

            // Enumerate all connected monitors (single or multi-monitor setups).
            await LoadMonitorsAsync();

            // Load saved settings
            _logger.LogInformation("Loading saved settings...");
            var settings = await _settingsService.LoadSettingsAsync();
            var savedPreset = settings.Broadcast?.QualityPreset ?? StreamingQualityPreset.Balanced;
            SelectedQuality = QualityOptions.FirstOrDefault(q => q.Preset == savedPreset) ?? QualityOptions[1];
            ApplyQualityProfile(SelectedQuality!.Profile);

            if (settings.Broadcast != null)
            {
                _logger.LogInformation("Settings found, loading broadcast settings");
                Port = settings.Broadcast.Port;
                Pin = settings.Broadcast.Pin ?? string.Empty;
                RequirePin = settings.Broadcast.RequirePin;
            }

            // Ensure bitrate is valid (fix corrupted settings)
            if (Bitrate <= 0 || Bitrate > 50)
            {
                _logger.LogWarning("Invalid bitrate detected ({Bitrate}), resetting to default 5 Mbps", Bitrate);
                Bitrate = 5;
            }

            var savedTransport = settings.Broadcast?.Transport ?? TransportMode.Rtp;
            SelectedTransport = TransportOptions.FirstOrDefault(t => t.Mode == savedTransport) ?? TransportOptions[0];

            _logger.LogInformation("BroadcastViewModel initialized with Bitrate={Bitrate}, Framerate={Framerate}, Resolution={Width}x{Height}", Bitrate, Framerate, Width, Height);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize BroadcastViewModel");
            StatusMessage = "Failed to initialize";
        }
    }

    /// <summary>
    /// Enumerates all connected monitors and selects the primary one by default.
    /// </summary>
    private async Task LoadMonitorsAsync()
    {
        Monitors.Clear();

        try
        {
            var monitors = await _screenCapturer.EnumerateMonitorsAsync();
            foreach (var m in monitors)
            {
                Monitors.Add(new MonitorInfoViewModel
                {
                    DeviceName = m.DeviceName,
                    DisplayName = m.DisplayName,
                    Width = m.Width,
                    Height = m.Height,
                    Left = m.Left,
                    Top = m.Top,
                    IsPrimary = m.IsPrimary
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enumerate monitors");
        }

        // Select the primary monitor, falling back to the first available one.
        SelectedMonitor = Monitors.FirstOrDefault(m => m.IsPrimary) ?? Monitors.FirstOrDefault();

        _logger.LogInformation("Loaded {Count} monitor(s), selected {Selected}",
            Monitors.Count, SelectedMonitor?.DisplayName ?? "none");
    }

    /// <summary>
    /// Applies the user-selected stream resolution to the encoder.
    /// Capturing always happens at the monitor's native size; the encoder scales
    /// the frame down to this resolution.
    /// </summary>
    partial void OnSelectedResolutionChanged(ResolutionOption? value)
    {
        if (value is { Width: > 0, Height: > 0 })
        {
            Width = value.Width;
            Height = value.Height;
        }
    }

    /// <summary>
    /// Loads available network interfaces.
    /// </summary>
    private void LoadNetworkInterfaces()
    {
        NetworkInterfaces.Clear();
        
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                nic.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            {
                var ipProps = nic.GetIPProperties();
                var ipv4Address = ipProps.UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);

                if (ipv4Address != null)
                {
                    NetworkInterfaces.Add(new NetworkInterfaceInfo
                    {
                        Id = nic.Id,
                        Name = nic.Name,
                        Description = nic.Description,
                        IpAddress = ipv4Address.Address.ToString(),
                        Type = GetInterfaceTypeName(nic.NetworkInterfaceType)
                    });
                }
            }
        }

        // Prefer a real wired connection (Ethernet) over Wi-Fi or virtual adapters,
        // which gives the most stable LAN streaming performance.
        SelectedNetworkInterface =
            NetworkInterfaces.FirstOrDefault(i => i.Type == "Ethernet") ??
            NetworkInterfaces.FirstOrDefault(i => i.Type == "Wi-Fi") ??
            NetworkInterfaces.FirstOrDefault();

        _logger.LogInformation("Loaded {Count} network interface(s), selected {Selected}",
            NetworkInterfaces.Count, SelectedNetworkInterface?.ToString() ?? "none");
    }

    /// <summary>
    /// Maps a .NET network interface type to a friendly connection label.
    /// </summary>
    private static string GetInterfaceTypeName(System.Net.NetworkInformation.NetworkInterfaceType type) => type switch
    {
        System.Net.NetworkInformation.NetworkInterfaceType.Ethernet
            or System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet
            or System.Net.NetworkInformation.NetworkInterfaceType.FastEthernetT
            or System.Net.NetworkInformation.NetworkInterfaceType.FastEthernetFx
            or System.Net.NetworkInformation.NetworkInterfaceType.Ethernet3Megabit => "Ethernet",
        System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211 => "Wi-Fi",
        System.Net.NetworkInformation.NetworkInterfaceType.Ppp => "PPP",
        System.Net.NetworkInformation.NetworkInterfaceType.Tunnel => "Tunnel",
        _ => "Other"
    };

    /// <summary>
    /// Starts the broadcast.
    /// Implements Requirements 3.1-3.6, 5.1-5.7, 6.1-6.6
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStartBroadcast))]
    private async Task StartBroadcastAsync()
    {
        try
        {
            IsBusy = true;
            _logger.LogInformation("StartBroadcastAsync called");
            StatusMessage = "Validating settings...";

            // Validate IP address
            if (SelectedNetworkInterface == null)
            {
                _logger.LogWarning("No network interface selected");
                StatusMessage = "Please select a network interface";
                return;
            }

            _logger.LogInformation("Selected network interface: {Interface}", SelectedNetworkInterface.Name);

            // Validate port
            if (!_validationService.ValidatePort(Port, out var portError))
            {
                _logger.LogWarning("Port validation failed: {Error}", portError);
                StatusMessage = portError;
                return;
            }

            _logger.LogInformation("Port validated: {Port}", Port);

            // Validate PIN if required
            _logger.LogInformation("Checking PIN requirement: {RequirePin}", RequirePin);
            if (RequirePin && !_validationService.ValidatePin(Pin, out var pinError))
            {
                _logger.LogWarning("PIN validation failed: {Error}", pinError);
                StatusMessage = pinError;
                return;
            }

            // Validate encoding settings
            _logger.LogInformation("Validating bitrate: {Bitrate} Kbps", Bitrate * 1000);
            if (!_validationService.ValidateBitrate(Bitrate * 1000, out var bitrateError))
            {
                _logger.LogWarning("Bitrate validation failed: {Error}", bitrateError);
                StatusMessage = bitrateError;
                return;
            }

            _logger.LogInformation("Validating framerate: {Framerate} fps", Framerate);
            if (!_validationService.ValidateFramerate(Framerate, out var framerateError))
            {
                _logger.LogWarning("Framerate validation failed: {Error}", framerateError);
                StatusMessage = framerateError;
                return;
            }

            StatusMessage = "Checking port availability...";
            _logger.LogInformation("Checking port availability...");
            var (isAvailable, availabilityError) = await _validationService.ValidatePortAvailabilityAsync(Port);
            if (!isAvailable)
            {
                _logger.LogWarning("Port not available: {Error}", availabilityError);
                StatusMessage = availabilityError;
                return;
            }

            _logger.LogInformation("Port is available");

            StatusMessage = "Starting broadcast server...";
            _logger.LogInformation("Starting broadcast server on {IP}:{Port}", SelectedNetworkInterface.IpAddress, Port);

            await PrepareEncoderForLanAsync();

            // Start the stream server with the (possibly downshifted) profile so
            // viewers never handshake at a size the presenter cannot sustain.
            var ipAddress = IPAddress.Parse(SelectedNetworkInterface.IpAddress);
            var transport = SelectedTransport?.Mode ?? TransportMode.Rtp;
            await _streamServer.StartAsync(ipAddress, Port, RequirePin ? Pin : string.Empty,
                Width, Height, Framerate, EffectiveBitrateBps, transport, maxClients: 5);
            _logger.LogInformation("Media transport selected: {Transport}", transport);

            IsBroadcasting = true;
            ServerEndpoint = $"{SelectedNetworkInterface.IpAddress}:{Port}";
            StatusMessage = $"Broadcasting on {ServerEndpoint}";
            _logger.LogInformation("Broadcast started successfully on {Endpoint}", ServerEndpoint);

            // Start screen capture and broadcast loop
            _broadcastCts = new CancellationTokenSource();
            _broadcastTask = Task.Run(() => BroadcastLoopAsync(_broadcastCts.Token), _broadcastCts.Token);

            // Save settings
            var settings = await _settingsService.LoadSettingsAsync();
            if (settings.Broadcast != null)
            {
                settings.Broadcast.Port = Port;
                settings.Broadcast.Pin = Pin;
                settings.Broadcast.RequirePin = RequirePin;
                settings.Broadcast.Encoding.Bitrate = (int)EffectiveBitrateBps;
                settings.Broadcast.Encoding.Framerate = Framerate;
                settings.Broadcast.Encoding.Width = Width;
                settings.Broadcast.Encoding.Height = Height;
                settings.Broadcast.Transport = transport;
                settings.Broadcast.MaxClients = 5;
                if (SelectedQuality != null)
                {
                    settings.Broadcast.QualityPreset = SelectedQuality.Preset;
                }
                await _settingsService.SaveSettingsAsync(settings);
            }

            _logger.LogInformation("Broadcast started on {Endpoint}", ServerEndpoint);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start broadcast");
            StatusMessage = $"Failed to start broadcast: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Determines if StartBroadcast can execute.
    /// </summary>
    private bool CanStartBroadcast() => !IsBroadcasting && !IsBusy;

    /// <summary>
    /// Pauses screen streaming while keeping client sessions alive.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanPauseBroadcast))]
    private void PauseBroadcast()
    {
        if (!IsBroadcasting || IsPaused) return;
        IsPaused = true;
        StatusMessage = "Broadcast paused";
        _logger.LogInformation("Broadcast paused");
    }

    private bool CanPauseBroadcast() => IsBroadcasting && !IsPaused && !IsBusy;

    /// <summary>
    /// Resumes screen streaming and immediately requests an IDR keyframe so clients catch up.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanResumeBroadcast))]
    private void ResumeBroadcast()
    {
        if (!IsBroadcasting || !IsPaused) return;
        IsPaused = false;
        _videoEncoder.RequestKeyframe();
        StatusMessage = $"Broadcasting on {ServerEndpoint}";
        _logger.LogInformation("Broadcast resumed");
    }

    private bool CanResumeBroadcast() => IsBroadcasting && IsPaused && !IsBusy;

    /// <summary>
    /// Copies the server endpoint to clipboard.
    /// </summary>
    [RelayCommand]
    private void CopyEndpoint()
    {
        if (!string.IsNullOrEmpty(ServerEndpoint))
        {
            Clipboard.SetText(ServerEndpoint);
            StatusMessage = "Endpoint copied to clipboard";
            _logger.LogInformation("Endpoint copied to clipboard: {Endpoint}", ServerEndpoint);
        }
    }

    /// <summary>
    /// Background loop that captures and broadcasts video frames.
    /// </summary>
    private async Task BroadcastLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("BroadcastLoopAsync started");

            _metrics.EncoderIdentity = _videoEncoder.EncoderIdentity;
            _metrics.EncoderHardware = _videoEncoder.IsHardwareAccelerated;

            // Initialize screen capturer.
            // The capturer reads the monitor's native rectangle but blits it scaled
            // straight to the stream resolution, so all later stages (pixel copy,
            // colour conversion) work on the smaller frame.
            var captureWidth = SelectedMonitor is { Width: > 0 } ? SelectedMonitor.Width : Width;
            var captureHeight = SelectedMonitor is { Height: > 0 } ? SelectedMonitor.Height : Height;

            var monitorInfo = new MonitorInfo
            {
                DeviceName = SelectedMonitor?.DeviceName ?? "\\\\.\\DISPLAY1",
                DisplayName = SelectedMonitor?.DisplayName ?? "Primary Display",
                Width = captureWidth,
                Height = captureHeight,
                Left = SelectedMonitor?.Left ?? 0,
                Top = SelectedMonitor?.Top ?? 0,
                IsPrimary = SelectedMonitor?.IsPrimary ?? true
            };

            await _screenCapturer.InitializeAsync(monitorInfo, Framerate, Width, Height);
            _logger.LogInformation("Screen capturer initialized: source {CaptureWidth}x{CaptureHeight} -> output {Width}x{Height} @ {Fps}fps",
                captureWidth, captureHeight, Width, Height, Framerate);

            // Subscribe to frame captured events
            _screenCapturer.FrameCaptured += OnFrameCaptured;

            // Start capture and encoding pipeline immediately so the first frame is ready
            // and warm as soon as any client connects (eliminates initial display delay)
            await _screenCapturer.StartCaptureAsync();
            _logger.LogInformation("Screen capture started immediately");

            _encodeLoopTask = Task.Run(() => EncodeLoopAsync(cancellationToken), cancellationToken);

            StatusMessage = $"Broadcasting on {ServerEndpoint} - Capturing screen";

            // Keep running until cancelled
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(1000, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in broadcast loop");
            StatusMessage = $"Broadcast error: {ex.Message}";
        }
        finally
        {
            _logger.LogInformation("BroadcastLoopAsync ended");
            await StopCaptureAsync();
        }
    }

    /// <summary>
    /// Posts the newest captured frame for the encode loop. An older unpublished
    /// frame is dropped immediately so the pipeline never queues delay.
    /// </summary>
    private void OnFrameCaptured(CapturedFrame frame)
    {
        _metrics.RecordCaptured();

        CapturedFrame? replaced;
        lock (_latestFrameLock)
        {
            replaced = _latestFrame;
            _latestFrame = frame;
        }

        if (replaced != null)
        {
            _metrics.RecordDroppedRawFrame();
            ReturnCapturedFrame(replaced);
        }

        _frameReady.Set();
    }

    /// <summary>
    /// Encodes the latest posted frame on a dedicated worker so capture never
    /// waits on Media Foundation, and a slow encode never builds a backlog.
    /// </summary>
    private async Task EncodeLoopAsync(CancellationToken cancellationToken)
    {
        var waitHandles = new[] { _frameReady, cancellationToken.WaitHandle };

        while (!cancellationToken.IsCancellationRequested)
        {
            WaitHandle.WaitAny(waitHandles);

            CapturedFrame? frame;
            lock (_latestFrameLock)
            {
                frame = _latestFrame;
                _latestFrame = null;
            }

            if (frame == null)
            {
                continue;
            }

            if (IsPaused)
            {
                ReturnCapturedFrame(frame);
                continue;
            }

            try
            {
                _frameNumber++;
                var encodeStart = Stopwatch.GetTimestamp();
                var encodedFrame = await _videoEncoder.EncodeAsync(frame, cancellationToken).ConfigureAwait(false);
                var encodeTicks = Stopwatch.GetTimestamp() - encodeStart;

                if (encodedFrame == null)
                {
                    continue;
                }

                _metrics.RecordEncoded(encodedFrame.Data.Length, encodeTicks);
                await _streamServer.BroadcastFrameAsync(encodedFrame, cancellationToken).ConfigureAwait(false);
                RefreshMetricsIfDue();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error encoding frame #{FrameNumber}", _frameNumber);
            }
            finally
            {
                ReturnCapturedFrame(frame);
            }
        }

        DrainLatestFrame();
    }

    /// <summary>
    /// Samples the metrics once per second and publishes them to the view
    /// (Section 4.10). Rates must be sampled regularly to stay meaningful.
    /// </summary>
    private void RefreshMetricsIfDue()
    {
        var now = Stopwatch.GetTimestamp();
        if (now - _lastMetricsRefresh < Stopwatch.Frequency)
        {
            return;
        }

        _lastMetricsRefresh = now;

        CaptureFps = _metrics.CaptureFps.Sample();
        ProcessingFps = _metrics.ProcessingFps.Sample();
        ProcessingMs = _metrics.ProcessingDuration.AverageMilliseconds;
        EncodeFps = _metrics.EncodeFps.Sample();
        EncodeMs = _metrics.EncodeDuration.AverageMilliseconds;
        EncodedBitrateMbps = _metrics.EncodedBytesPerSecond.Sample() * 8.0 / 1_000_000.0;
        DistributionFps = _metrics.DistributionFps.Sample();
        DroppedRawFrames = _metrics.DroppedRawFrames;
        SenderDroppedAccessUnits = _metrics.SenderDroppedAccessUnits;
        ActiveViewers = _sessionManager.ActiveSessionCount;
        EncoderInfo = _metrics.EncoderIdentity;
        CpuPercent = _metrics.Process.SampleCpuPercent();
        MemoryMb = _metrics.Process.WorkingSetBytes / (1024.0 * 1024.0);

        MaybeDownshiftForWeakDevice();
        RefreshClientStats();
    }

    /// <summary>
    /// If encode time consistently exceeds the frame budget, lower capture FPS
    /// instead of letting the pipeline pile up. Resolution stays the same so
    /// viewers do not need a new handshake.
    /// </summary>
    private void MaybeDownshiftForWeakDevice()
    {
        if (!IsBroadcasting || Framerate <= 15)
        {
            _slowEncodeSeconds = 0;
            return;
        }

        var budgetMs = 1000.0 / Framerate;
        if (EncodeMs > budgetMs)
        {
            _slowEncodeSeconds++;
        }
        else
        {
            _slowEncodeSeconds = 0;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_slowEncodeSeconds < 3 || now - _lastDownshiftTicks < Stopwatch.Frequency * 10L)
        {
            return;
        }

        var reduced = Framerate >= 24 ? 15 : 15;
        if (Framerate >= 30)
        {
            reduced = 24;
        }

        if (reduced >= Framerate)
        {
            return;
        }

        Framerate = reduced;
        _screenCapturer.SetTargetFps(reduced);
        _videoEncoder.SetTargetFps(reduced);
        _lastDownshiftTicks = now;
        _slowEncodeSeconds = 0;
        StatusMessage = $"Device is slow — lowered stream to {reduced} fps to keep latency stable";
        _logger.LogWarning("Auto-downshifted capture to {Fps} fps (encode {EncodeMs:F1} ms)", reduced, EncodeMs);
    }

    private static void ReturnCapturedFrame(CapturedFrame frame)
    {
        if (frame.ReturnToPool != null)
        {
            frame.ReturnToPool();
            return;
        }

        (frame.Bitmap as IDisposable)?.Dispose();
    }

    partial void OnSelectedQualityChanged(QualityOption? value)
    {
        if (value == null || IsBroadcasting)
        {
            return;
        }

        ApplyQualityProfile(value.Profile);
    }

    private long EffectiveBitrateBps =>
        SelectedQuality is { Profile.BitrateBps: > 0 } quality
            ? quality.Profile.BitrateBps
            : Math.Max(1, Bitrate) * 1_000_000L;

    private void ApplyQualityProfile(StreamingQualityProfile profile)
    {
        Width = profile.Width;
        Height = profile.Height;
        Framerate = profile.Framerate;
        Bitrate = Math.Max(1, (int)Math.Round(profile.BitrateBps / 1_000_000.0));
        SelectedResolution = Resolutions.FirstOrDefault(r => r.Width == profile.Width && r.Height == profile.Height)
                             ?? Resolutions[1];
    }

    /// <summary>
    /// Refreshes each connected viewer's per-viewer send statistics (queue depth
    /// and drops) for the clients list.
    /// </summary>
    private void RefreshClientStats()
    {
        if (ConnectedClients.Count == 0)
        {
            return;
        }

        var stats = _sessionManager.GetAllSessions()
            .ToDictionary(s => s.SessionId, s => s.MediaStatistics);

        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
        {
            foreach (var client in ConnectedClients)
            {
                if (stats.TryGetValue(client.SessionId, out var s))
                {
                    client.AccessUnitsSent = s.AccessUnitsSent;
                    client.QueueDepth = s.QueueDepth;
                    client.DroppedAccessUnits = s.DroppedAccessUnits;
                }
            }
        });
    }

    /// <summary>
    /// Initializes the encoder before the control server advertises StreamConfig.
    /// A software encoder on a weak PC is forced onto the Smooth profile so
    /// viewers never join a 1080p session the presenter cannot sustain.
    /// </summary>
    private async Task PrepareEncoderForLanAsync()
    {
        try
        {
            await _videoEncoder.InitializeAsync(Width, Height, Framerate, EffectiveBitrateBps, true);
        }
        catch (Exception ex) when (Framerate > 30)
        {
            _logger.LogWarning(ex,
                "Encoder failed to initialize at {Width}x{Height} @ {Fps}fps; falling back to 30fps",
                Width, Height, Framerate);
            _videoEncoder.Dispose();
            Framerate = 30;
            await _videoEncoder.InitializeAsync(Width, Height, Framerate, EffectiveBitrateBps, true);
        }

        _metrics.EncoderIdentity = _videoEncoder.EncoderIdentity;
        _metrics.EncoderHardware = _videoEncoder.IsHardwareAccelerated;
        EncoderInfo = _videoEncoder.EncoderIdentity;

        var needsSmooth = !_videoEncoder.IsHardwareAccelerated
            && (SelectedQuality?.Preset != StreamingQualityPreset.Smooth || Framerate > 30);

        if (!needsSmooth)
        {
            _logger.LogInformation("Video encoder ready: {Identity}", _videoEncoder.EncoderIdentity);
            return;
        }

        _logger.LogWarning(
            "No hardware encoder ({Identity}); switching to Smooth profile before viewers connect",
            _videoEncoder.EncoderIdentity);

        _videoEncoder.Dispose();
        ApplyQualityProfile(StreamingQualityProfile.Smooth);
        SelectedQuality = QualityOptions.FirstOrDefault(q => q.Preset == StreamingQualityPreset.Smooth)
                          ?? QualityOptions[0];

        await _videoEncoder.InitializeAsync(Width, Height, Framerate, EffectiveBitrateBps, true);
        _metrics.EncoderIdentity = _videoEncoder.EncoderIdentity;
        _metrics.EncoderHardware = _videoEncoder.IsHardwareAccelerated;
        EncoderInfo = _videoEncoder.EncoderIdentity;
        StatusMessage = "No hardware encoder — using Smooth profile so the stream stays usable";
        _logger.LogInformation("Video encoder reinitialized at Smooth: {Identity}", _videoEncoder.EncoderIdentity);
    }

    private void DrainLatestFrame()
    {
        CapturedFrame? leftover;
        lock (_latestFrameLock)
        {
            leftover = _latestFrame;
            _latestFrame = null;
        }

        if (leftover != null)
        {
            ReturnCapturedFrame(leftover);
        }
    }

    /// <summary>
    /// Stops screen capture.
    /// </summary>
    private async Task StopCaptureAsync()
    {
        try
        {
            _screenCapturer.FrameCaptured -= OnFrameCaptured;
            _frameReady.Set();

            if (_encodeLoopTask != null)
            {
                try
                {
                    await Task.WhenAny(_encodeLoopTask, Task.Delay(TimeSpan.FromSeconds(2)));
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown.
                }

                _encodeLoopTask = null;
            }

            DrainLatestFrame();
            await _screenCapturer.StopCaptureAsync();
            _logger.LogInformation("Screen capture stopped");

            _videoEncoder?.Dispose();
            _logger.LogInformation("Video encoder disposed");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping screen capture");
        }
    }

    /// <summary>
    /// Stops the broadcast.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStopBroadcast))]
    private async Task StopBroadcastAsync()
    {
        try
        {
            IsBusy = true;
            _logger.LogInformation("StopBroadcastAsync called");

            // Cancel broadcast loop
            _broadcastCts?.Cancel();

            // Wait for broadcast task to complete (it swallows cancellation internally)
            if (_broadcastTask != null)
            {
                try
                {
                    await _broadcastTask;
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown
                }
            }

            // Stop stream server
            await _streamServer.StopAsync();

            _broadcastCts?.Dispose();
            _broadcastCts = null;
            _broadcastTask = null;

            IsBroadcasting = false;
            IsPaused = false;
            ServerEndpoint = string.Empty;
            StatusMessage = "Broadcast stopped";
            _logger.LogInformation("Broadcast stopped");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping broadcast");
            StatusMessage = $"Error stopping broadcast: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Cancels all broadcast operations without blocking the caller.
    /// Used when the application is closing so the window closes immediately.
    /// </summary>
    public void Shutdown()
    {
        try
        {
            _broadcastCts?.Cancel();

            if (_streamServer.IsRunning)
            {
                _ = _streamServer.StopAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during broadcast shutdown");
        }
    }

    /// <summary>
    /// Determines if broadcast can be stopped.
    /// </summary>
    private bool CanStopBroadcast() => IsBroadcasting && !IsBusy;

    /// <summary>
    /// Kicks a client from the broadcast.
    /// </summary>
    [RelayCommand]
    private async Task KickClientAsync(string sessionId)
    {
        try
        {
            await _sessionManager.DisconnectSessionAsync(sessionId, "Kicked by broadcaster");
            _logger.LogInformation("Client {SessionId} kicked", sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to kick client {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// Blocks a client IP address.
    /// </summary>
    [RelayCommand]
    private async Task BlockClientAsync(string ipAddress)
    {
        try
        {
            var ip = IPAddress.Parse(ipAddress);
            _sessionManager.BlockIpAddress(ip);
            
            // Kick the client if connected
            var session = _sessionManager.GetAllSessions()
                .FirstOrDefault(s => (s.RemoteEndPoint as System.Net.IPEndPoint)?.Address.ToString() == ipAddress);
            
            if (session != null)
            {
                await _sessionManager.DisconnectSessionAsync(session.SessionId, "IP blocked");
            }

            _logger.LogInformation("IP {IpAddress} blocked", ipAddress);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to block IP {IpAddress}", ipAddress);
        }
    }

    /// <summary>
    /// Temporarily blocks a client's IP address for the requested duration and
    /// kicks it if it is currently connected. The client cannot rejoin until the
    /// time-out expires.
    /// </summary>
    [RelayCommand]
    private async Task TimeoutClientAsync(ClientTimeoutRequest? request)
    {
        if (request?.Client == null)
        {
            return;
        }

        try
        {
            var ip = IPAddress.Parse(request.Client.IpAddress);
            var minutes = Math.Max(1, request.Minutes);

            _sessionManager.BlockIpAddressFor(ip, TimeSpan.FromMinutes(minutes));

            await _sessionManager.DisconnectSessionAsync(
                request.Client.SessionId, $"Timed out for {minutes} minute(s)");

            _logger.LogInformation("Client {IpAddress} timed out for {Minutes} minute(s)", request.Client.IpAddress, minutes);
            StatusMessage = $"{request.Client.IpAddress} timed out for {minutes} minute(s)";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to time out client {IpAddress}", request.Client.IpAddress);
        }
    }

    /// <summary>
    /// Handles session added event.
    /// </summary>
    private void OnSessionAdded(object? sender, SessionEventArgs e)
    {
        // Session is added in OnClientConnected
    }

    /// <summary>
    /// Handles session removed event.
    /// </summary>
    private void OnSessionRemoved(object? sender, SessionEventArgs e)
    {
        var client = ConnectedClients.FirstOrDefault(c => c.SessionId == e.SessionId);
        if (client != null)
        {
            ConnectedClients.Remove(client);
        }
    }

    /// <summary>
    /// Handles client connected event.
    /// </summary>
    private void OnClientConnected(object? sender, ClientConnectedEventArgs e)
    {
        var session = _sessionManager.GetSession(e.SessionId);
        if (session != null)
        {
            // Use Dispatcher to update UI from background thread
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                ConnectedClients.Add(new ClientInfoViewModel
                {
                    SessionId = session.SessionId,
                    IpAddress = (session.RemoteEndPoint as System.Net.IPEndPoint)?.Address.ToString() ?? "Unknown",
                    ConnectedTime = DateTime.Now,
                    ConnectionState = session.ConnectionState.ToString(),
                    BytesSent = session.BytesSent
                });

                StatusMessage = $"Client connected: {e.SessionId}";
            });
        }
    }

    /// <summary>
    /// Handles the event raised once a client can receive the stream. A client can
    /// only decode starting from a keyframe, so force the encoder to emit one right
    /// away instead of waiting for the next periodic keyframe.
    /// </summary>
    private void OnClientStreaming(object? sender, ClientConnectedEventArgs e)
    {
        _videoEncoder.RequestKeyframe();
        _logger.LogInformation("Requested keyframe for newly streaming client {SessionId}", e.SessionId);
    }

    /// <summary>
    /// Handles a keyframe request raised by a viewer's media sender (e.g. after the
    /// RTP sender dropped an access unit for a slow viewer).
    /// </summary>
    private void OnKeyframeRequired(object? sender, ClientConnectedEventArgs e)
    {
        _videoEncoder.RequestKeyframe();
        _logger.LogInformation("Requested keyframe after media drop for client {SessionId}", e.SessionId);
    }

    /// <summary>
    /// Handles client disconnected event.
    /// </summary>
    private void OnClientDisconnected(object? sender, ClientDisconnectedEventArgs e)
    {
        // Use Dispatcher to update UI from background thread
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            var client = ConnectedClients.FirstOrDefault(c => c.SessionId == e.SessionId);
            if (client != null)
            {
                ConnectedClients.Remove(client);
            }

            StatusMessage = $"Client disconnected: {e.SessionId}";
        });
    }
}

/// <summary>
/// View model for network interface information.
/// </summary>
public class NetworkInterfaceInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Label shown in the UI, including the connection type (Ethernet / Wi-Fi).
    /// </summary>
    public string DisplayName => string.IsNullOrEmpty(Type)
        ? $"{Name} ({IpAddress})"
        : $"{Name} — {Type} ({IpAddress})";

    public override string ToString() => DisplayName;
}

/// <summary>
/// View model for a selectable stream resolution.
/// </summary>
public class ResolutionOption
{
    public string DisplayName { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }

    public override string ToString() => DisplayName;
}

/// <summary>
/// View model for a selectable media transport (TCP or RTP/UDP).
/// </summary>
public class TransportOption
{
    public string DisplayName { get; set; } = string.Empty;
    public TransportMode Mode { get; set; }

    public override string ToString() => DisplayName;
}

/// <summary>
/// View model for a named LAN quality recipe.
/// </summary>
public sealed class QualityOption
{
    public QualityOption(StreamingQualityProfile profile)
    {
        Profile = profile;
        Preset = profile.Preset;
        DisplayName = profile.DisplayName;
    }

    public StreamingQualityProfile Profile { get; }
    public StreamingQualityPreset Preset { get; }
    public string DisplayName { get; }

    public override string ToString() => DisplayName;
}

/// <summary>
/// View model for monitor information.
/// </summary>
public class MonitorInfoViewModel
{
    public string DeviceName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public int Left { get; set; }
    public int Top { get; set; }
    public bool IsPrimary { get; set; }

    public override string ToString() => $"{DisplayName} ({Width}x{Height})";
}

/// <summary>
/// View model for connected client information, including the per-viewer send
/// statistics refreshed by the diagnostics loop (Section 4.10).
/// </summary>
public partial class ClientInfoViewModel : ObservableObject
{
    public string SessionId { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public DateTime ConnectedTime { get; set; }
    public string ConnectionState { get; set; } = string.Empty;
    public long BytesSent { get; set; }

    /// <summary>Access units handed to this viewer's media sender.</summary>
    [ObservableProperty]
    private long _accessUnitsSent;

    /// <summary>Current depth of this viewer's media send queue.</summary>
    [ObservableProperty]
    private int _queueDepth;

    /// <summary>Access units dropped for this viewer (slow-viewer back-pressure).</summary>
    [ObservableProperty]
    private long _droppedAccessUnits;
}

/// <summary>
/// Parameter for <see cref="BroadcastViewModel.TimeoutClientCommand"/> carrying the
/// target client and the chosen time-out duration.
/// </summary>
public class ClientTimeoutRequest
{
    public ClientInfoViewModel Client { get; init; } = null!;
    public int Minutes { get; init; }
}

/// <summary>
/// Combines a <see cref="ClientInfoViewModel"/> (from the item template) and a
/// fixed minute value (from a menu item) into a <see cref="ClientTimeoutRequest"/>.
/// </summary>
public sealed class TimeoutParameterConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length == 2 && values[0] is ClientInfoViewModel client)
        {
            var minutes = values[1] switch
            {
                int value => value,
                _ => int.TryParse(values[1]?.ToString(), out var parsed) ? parsed : 0
            };

            if (minutes > 0)
            {
                return new ClientTimeoutRequest { Client = client, Minutes = minutes };
            }
        }

        return null;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
