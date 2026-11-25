# Design Document: LAN Screen Streaming WPF Application

## Overview

The LAN Screen Streaming WPF application is a real-time screen streaming solution for closed LAN environments, built with WPF on .NET 8. The application operates in two distinct modes: **Broadcast** (server) and **Receive** (client), enabling low-latency (≤150ms) screen sharing across multiple receivers with hardware-accelerated H.264 encoding/decoding.

### Key Design Goals

1. **Real-time Performance**: Achieve glass-to-glass latency ≤150ms at 1080p 30fps
2. **Self-Healing Connectivity**: Automatic reconnection with exponential backoff and heartbeat monitoring
3. **Resource Efficiency**: GPU hardware acceleration for capture, encoding, and decoding; <15% CPU usage
4. **Robust Protocol**: Custom TCP-based binary protocol with packet framing, sequencing, and validation
5. **Professional UX**: Dark vMix-style interface with comprehensive logging and connection management
6. **Offline Operation**: Complete functionality within isolated LAN environments

### Technology Stack

- **Framework**: WPF on .NET 8
- **Architecture**: MVVM with CommunityToolkit.Mvvm
- **Dependency Injection**: Microsoft.Extensions.Hosting and Microsoft.Extensions.DependencyInjection
- **Logging**: Serilog with file and in-memory sinks
- **Video Encoding**: Media Foundation (hardware) with FFmpeg fallback (software)
- **Screen Capture**: Windows Graphics Capture (WGC) or DXGI Desktop Duplication
- **Networking**: System.Net.Sockets with System.Threading.Channels for queuing
- **Configuration**: System.Text.Json for settings persistence

## Architecture

### High-Level System Architecture

```mermaid
graph TB
    subgraph "Presentation Layer (WPF)"
        MainWindow[MainWindow]
        BroadcastView[BroadcastView]
        ReceiveView[ReceiveView]
        LogView[LogView]
        SettingsView[SettingsView]
    end
    
    subgraph "ViewModel Layer"
        MainVM[MainViewModel]
        BroadcastVM[BroadcastViewModel]
        ReceiveVM[ReceiveViewModel]
        LogVM[LogViewModel]
        SettingsVM[SettingsViewModel]
    end
    
    subgraph "Service Layer"
        StreamServer[StreamServer]
        StreamClient[StreamClient]
        SessionManager[SessionManager]
        ScreenCapturer[IScreenCapturer]
        VideoEncoder[IVideoEncoder]
        VideoDecoder[IVideoDecoder]
        ValidationService[ValidationService]
        SettingsService[SettingsService]
        LoggingService[LoggingService]
    end
    
    subgraph "Infrastructure Layer"
        PacketFraming[PacketSerializer]
        NetworkTransport[TcpListener/TcpClient]
        Hardware[GPU/Direct3D11]
    end
    
    MainWindow --> MainVM
    BroadcastView --> BroadcastVM
    ReceiveView --> ReceiveVM
    LogView --> LogVM
    SettingsView --> SettingsVM
    
    BroadcastVM --> StreamServer
    BroadcastVM --> ScreenCapturer
    ReceiveVM --> StreamClient
    
    StreamServer --> SessionManager
    StreamServer --> VideoEncoder
    SessionManager --> PacketFraming
    
    StreamClient --> VideoDecoder
    StreamClient --> PacketFraming
    
    ScreenCapturer --> Hardware
    VideoEncoder --> Hardware
    VideoDecoder --> Hardware
    
    PacketFraming --> NetworkTransport
```

### MVVM Architecture Implementation

The application follows a strict MVVM (Model-View-ViewModel) pattern with clear separation of concerns:

**Views (XAML + minimal code-behind)**
- MainWindow: Application shell with mode switcher
- BroadcastView: Server-side UI (network/monitor selection, client list, controls)
- ReceiveView: Client-side UI (connection controls, video display)
- LogView: Log panel with filtering and search
- SettingsView: Configuration management

**ViewModels (CommunityToolkit.Mvvm)**
- Implement `ObservableObject` for property change notifications
- Use `RelayCommand` for UI interactions
- No direct View references
- Communicate with Services layer via dependency injection
- Use `Messenger` for cross-ViewModel communication

**Models (Domain Objects)**
- Packet definitions (Hello, Auth, VideoFrame, etc.)
- ConnectionState, StreamStatistics
- AppSettings, EncodingSettings
- Client connection metadata

**Services (Business Logic)**
- StreamServer, StreamClient: Core networking
- SessionManager: Multi-client management
- IScreenCapturer implementations: Screen capture
- IVideoEncoder/IVideoDecoder: Video processing
- ValidationService: Input validation
- SettingsService: Configuration persistence
- LoggingService: Structured logging

### Dependency Injection Container Configuration

```csharp
// App.xaml.cs
public partial class App : Application
{
    private IHost _host;
    
    protected override void OnStartup(StartupEventArgs e)
    {
        _host = Host.CreateDefaultBuilder()
            .ConfigureServices((context, services) =>
            {
                // ViewModels
                services.AddTransient<MainViewModel>();
                services.AddTransient<BroadcastViewModel>();
                services.AddTransient<ReceiveViewModel>();
                services.AddTransient<LogViewModel>();
                services.AddTransient<SettingsViewModel>();
                
                // Services - Singletons
                services.AddSingleton<IScreenCapturer, WgcCapturer>();
                services.AddSingleton<IVideoEncoder, MediaFoundationEncoder>();
                services.AddSingleton<IVideoDecoder, MediaFoundationDecoder>();
                services.AddSingleton<StreamServer>();
                services.AddSingleton<StreamClient>();
                services.AddSingleton<SessionManager>();
                services.AddSingleton<ValidationService>();
                services.AddSingleton<SettingsService>();
                services.AddSingleton<LoggingService>();
                
                // Serilog Configuration
                services.AddLogging(builder =>
                {
                    var logger = new LoggerConfiguration()
                        .MinimumLevel.Debug()
                        .WriteTo.File("logs/app-.log", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7)
                        .WriteTo.Sink(new InMemoryLogSink())
                        .CreateLogger();
                    
                    builder.AddSerilog(logger);
                });
                
                // Main Window
                services.AddSingleton<MainWindow>();
            })
            .Build();
        
        var mainWindow = _host.Services.GetRequiredService<MainWindow>();
        mainWindow.Show();
    }
}
```

## Components and Interfaces

### Networking Layer

#### Custom Binary Protocol

The protocol uses a packet-framed structure with a magic number for synchronization:

**Packet Structure**
```
┌─────────────────────────────────────────┐
│ Magic (2 bytes): 0x4C53 ("LS")         │
│ Version (1 byte): 0x01                  │
│ PacketType (1 byte): enum               │
│ SequenceNumber (4 bytes): uint32        │
│ Timestamp (8 bytes): int64 (ticks)      │
│ PayloadLength (4 bytes): uint32         │
│ Payload (variable): byte[]              │
│ CRC32 (4 bytes): uint32                 │
└─────────────────────────────────────────┘
Total Header Size: 24 bytes
```

**Packet Types**
```csharp
public enum PacketType : byte
{
    Hello = 0x01,           // Client → Server: Initial handshake
    HelloAck = 0x02,        // Server → Client: Handshake acknowledgment
    AuthRequest = 0x03,     // Server → Client: Request PIN authentication
    AuthResponse = 0x04,    // Client → Server: PIN submission
    AuthSuccess = 0x05,     // Server → Client: Authentication accepted
    AuthFailure = 0x06,     // Server → Client: Authentication rejected
    StreamConfig = 0x10,    // Server → Client: Stream configuration (resolution, fps, codec)
    VideoFrame = 0x11,      // Server → Client: H.264 encoded frame data
    Ping = 0x20,            // Bidirectional: Heartbeat request
    Pong = 0x21,            // Bidirectional: Heartbeat response
    Stats = 0x30,           // Client → Server: Performance statistics
    Bye = 0xFF              // Bidirectional: Graceful disconnect
}
```

**Packet Payloads**

*Hello Packet*
```csharp
public class HelloPacket
{
    public string ClientVersion { get; set; }      // e.g., "1.0.0"
    public string ClientName { get; set; }         // Hostname or user-defined name
    public int MaxResolutionWidth { get; set; }    // Client display capability
    public int MaxResolutionHeight { get; set; }
}
```

*StreamConfig Packet*
```csharp
public class StreamConfigPacket
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int Framerate { get; set; }
    public int Bitrate { get; set; }
    public string CodecProfile { get; set; }       // e.g., "H.264 High Profile"
}
```

*VideoFrame Packet*
```csharp
public class VideoFramePacket
{
    public long CaptureTimestamp { get; set; }     // For latency measurement
    public bool IsKeyframe { get; set; }
    public int FrameNumber { get; set; }
    public byte[] EncodedData { get; set; }        // H.264 NAL units
}
```

*Stats Packet*
```csharp
public class StatsPacket
{
    public int ReceivedFrames { get; set; }
    public int DroppedFrames { get; set; }
    public long AverageLatencyMs { get; set; }
    public long CurrentBitrate { get; set; }
}
```

#### Connection State Machine

```mermaid
stateDiagram-v2
    [*] --> Disconnected
    Disconnected --> Connecting: Connect()
    Connecting --> Handshaking: TCP Connected
    Connecting --> Error: Connection Failed
    Handshaking --> Authenticating: Hello Exchanged
    Handshaking --> Error: Timeout
    Authenticating --> Streaming: Auth Success
    Authenticating --> Error: Auth Failure
    Streaming --> Degraded: Heartbeat Missed
    Degraded --> Streaming: Heartbeat Restored
    Degraded --> Closing: Timeout Exceeded
    Streaming --> Closing: Disconnect()
    Error --> Reconnecting: Auto-Reconnect Enabled
    Closing --> Disconnected: Connection Closed
    Reconnecting --> Connecting: Backoff Elapsed
    Reconnecting --> Disconnected: Manual Stop
```

**State Definitions**
- **Disconnected**: No active connection
- **Connecting**: TCP connection in progress
- **Handshaking**: Exchanging Hello/HelloAck packets
- **Authenticating**: PIN validation in progress
- **Streaming**: Video data flowing normally
- **Degraded**: Heartbeat response delayed (10-30s)
- **Closing**: Graceful shutdown in progress
- **Error**: Fatal error occurred
- **Reconnecting**: Waiting for next reconnection attempt

#### StreamServer Class

```csharp
public class StreamServer
{
    private readonly SessionManager _sessionManager;
    private readonly IVideoEncoder _encoder;
    private readonly ILogger<StreamServer> _logger;
    private TcpListener _listener;
    private CancellationTokenSource _cts;
    
    public bool IsRunning { get; private set; }
    public IPEndPoint LocalEndPoint { get; private set; }
    
    public async Task StartAsync(IPAddress bindAddress, int port, string pin)
    {
        _listener = new TcpListener(bindAddress, port);
        _listener.Start(backlog: 20);
        LocalEndPoint = (IPEndPoint)_listener.LocalEndpoint;
        IsRunning = true;
        _cts = new CancellationTokenSource();
        
        _logger.LogInformation("Broadcast server started on {Endpoint}", LocalEndPoint);
        
        // Accept connections loop
        _ = Task.Run(() => AcceptClientsAsync(_cts.Token));
    }
    
    private async Task AcceptClientsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var tcpClient = await _listener.AcceptTcpClientAsync(ct);
                var session = await _sessionManager.CreateSessionAsync(tcpClient, ct);
                _ = Task.Run(() => HandleSessionAsync(session, ct));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error accepting client connection");
            }
        }
    }
    
    private async Task HandleSessionAsync(ClientSession session, CancellationToken ct)
    {
        try
        {
            // Handshake
            await session.WaitForHelloAsync(ct);
            await session.SendHelloAckAsync(ct);
            
            // Authentication
            await session.RequestAuthenticationAsync(ct);
            if (!await session.ValidateAuthAsync(ct))
            {
                await session.DisconnectAsync("Authentication failed");
                return;
            }
            
            // Send stream configuration
            var config = GetStreamConfig();
            await session.SendStreamConfigAsync(config, ct);
            
            // Start streaming to this client
            await StreamToClientAsync(session, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Session error for {ClientIP}", session.RemoteEndPoint);
            await session.DisconnectAsync($"Error: {ex.Message}");
        }
    }
    
    public async Task BroadcastFrameAsync(VideoFramePacket frame)
    {
        await _sessionManager.BroadcastToAllAsync(frame);
    }
    
    public async Task StopAsync()
    {
        _cts?.Cancel();
        _listener?.Stop();
        await _sessionManager.DisconnectAllAsync();
        IsRunning = false;
        _logger.LogInformation("Broadcast server stopped");
    }
}
```

#### SessionManager Class

```csharp
public class SessionManager
{
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new();
    private readonly ILogger<SessionManager> _logger;
    
    public IReadOnlyCollection<ClientSession> ActiveSessions => _sessions.Values;
    
    public async Task<ClientSession> CreateSessionAsync(TcpClient client, CancellationToken ct)
    {
        var session = new ClientSession(client, _logger);
        _sessions[session.SessionId] = session;
        
        _logger.LogInformation("Client connected: {ClientIP} (Session: {SessionId})", 
            session.RemoteEndPoint, session.SessionId);
        
        return session;
    }
    
    public async Task BroadcastToAllAsync(VideoFramePacket frame)
    {
        var tasks = _sessions.Values.Select(s => s.EnqueueFrameAsync(frame));
        await Task.WhenAll(tasks);
    }
    
    public async Task DisconnectSessionAsync(string sessionId, string reason)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            await session.DisconnectAsync(reason);
            _logger.LogInformation("Client disconnected: {ClientIP} - {Reason}", 
                session.RemoteEndPoint, reason);
        }
    }
    
    public async Task DisconnectAllAsync()
    {
        var tasks = _sessions.Values.Select(s => s.DisconnectAsync("Server shutdown"));
        await Task.WhenAll(tasks);
        _sessions.Clear();
    }
}
```

#### ClientSession Class

```csharp
public class ClientSession
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly Channel<VideoFramePacket> _frameQueue;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts;
    
    public string SessionId { get; }
    public IPEndPoint RemoteEndPoint { get; }
    public ConnectionState State { get; private set; }
    public DateTime ConnectedAt { get; }
    public long BytesSent { get; private set; }
    
    public ClientSession(TcpClient client, ILogger logger)
    {
        _client = client;
        _stream = client.GetStream();
        _logger = logger;
        _cts = new CancellationTokenSource();
        
        SessionId = Guid.NewGuid().ToString("N")[..8];
        RemoteEndPoint = (IPEndPoint)client.Client.RemoteEndPoint;
        ConnectedAt = DateTime.UtcNow;
        State = ConnectionState.Connecting;
        
        // Bounded queue: drop oldest frames if queue exceeds 100 packets
        _frameQueue = Channel.CreateBounded<VideoFramePacket>(new BoundedChannelOptions(100)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        
        // Start packet sender task
        _ = Task.Run(() => SendPacketsAsync(_cts.Token));
        _ = Task.Run(() => HeartbeatMonitorAsync(_cts.Token));
    }
    
    public async Task EnqueueFrameAsync(VideoFramePacket frame)
    {
        await _frameQueue.Writer.WriteAsync(frame);
    }
    
    private async Task SendPacketsAsync(CancellationToken ct)
    {
        await foreach (var frame in _frameQueue.Reader.ReadAllAsync(ct))
        {
            try
            {
                var packet = PacketSerializer.Serialize(PacketType.VideoFrame, frame);
                await _stream.WriteAsync(packet, ct);
                BytesSent += packet.Length;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send packet to {ClientIP}", RemoteEndPoint);
                break;
            }
        }
    }
    
    private async Task HeartbeatMonitorAsync(CancellationToken ct)
    {
        var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var lastPongTime = DateTime.UtcNow;
        
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                // Send ping
                var pingPacket = PacketSerializer.Serialize(PacketType.Ping, new { });
                await _stream.WriteAsync(pingPacket, ct);
                
                // Check for pong timeout
                var elapsed = DateTime.UtcNow - lastPongTime;
                if (elapsed.TotalSeconds > 30)
                {
                    _logger.LogWarning("Heartbeat timeout for {ClientIP}", RemoteEndPoint);
                    await DisconnectAsync("Heartbeat timeout");
                    break;
                }
                else if (elapsed.TotalSeconds > 10)
                {
                    State = ConnectionState.Degraded;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Heartbeat error for {ClientIP}", RemoteEndPoint);
                break;
            }
        }
    }
    
    public async Task DisconnectAsync(string reason)
    {
        State = ConnectionState.Closing;
        
        try
        {
            var byePacket = PacketSerializer.Serialize(PacketType.Bye, new { Reason = reason });
            await _stream.WriteAsync(byePacket);
        }
        catch { /* Best effort */ }
        
        _cts.Cancel();
        _frameQueue.Writer.Complete();
        _stream.Close();
        _client.Close();
        
        State = ConnectionState.Disconnected;
    }
}
```

#### StreamClient Class

```csharp
public class StreamClient
{
    private readonly IVideoDecoder _decoder;
    private readonly ILogger<StreamClient> _logger;
    private TcpClient _client;
    private NetworkStream _stream;
    private CancellationTokenSource _cts;
    
    public ConnectionState State { get; private set; }
    public IPEndPoint RemoteEndPoint { get; private set; }
    public long BytesReceived { get; private set; }
    public event Action<DecodedFrame> FrameReceived;
    
    public async Task ConnectAsync(string host, int port, string pin)
    {
        State = ConnectionState.Connecting;
        _cts = new CancellationTokenSource();
        
        _client = new TcpClient();
        await _client.ConnectAsync(host, port, _cts.Token);
        _stream = _client.GetStream();
        RemoteEndPoint = (IPEndPoint)_client.Client.RemoteEndPoint;
        
        _logger.LogInformation("Connected to broadcaster at {Endpoint}", RemoteEndPoint);
        
        // Handshake
        State = ConnectionState.Handshaking;
        await SendHelloAsync(_cts.Token);
        await ReceiveHelloAckAsync(_cts.Token);
        
        // Authentication
        State = ConnectionState.Authenticating;
        await ReceiveAuthRequestAsync(_cts.Token);
        await SendAuthResponseAsync(pin, _cts.Token);
        await ReceiveAuthResultAsync(_cts.Token);
        
        // Receive stream config
        var config = await ReceiveStreamConfigAsync(_cts.Token);
        await _decoder.InitializeAsync(config.Width, config.Height, config.Framerate);
        
        // Start receiving
        State = ConnectionState.Streaming;
        _ = Task.Run(() => ReceivePacketsAsync(_cts.Token));
        _ = Task.Run(() => HeartbeatAsync(_cts.Token));
    }
    
    private async Task ReceivePacketsAsync(CancellationToken ct)
    {
        var buffer = new byte[1024 * 1024]; // 1MB buffer
        
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var packet = await PacketSerializer.DeserializeAsync(_stream, ct);
                BytesReceived += packet.TotalLength;
                
                switch (packet.Type)
                {
                    case PacketType.VideoFrame:
                        var framePacket = packet.GetPayload<VideoFramePacket>();
                        var decodedFrame = await _decoder.DecodeAsync(framePacket.EncodedData, ct);
                        FrameReceived?.Invoke(decodedFrame);
                        break;
                    
                    case PacketType.Ping:
                        await SendPongAsync(ct);
                        break;
                    
                    case PacketType.Bye:
                        _logger.LogInformation("Server closed connection");
                        await DisconnectAsync();
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error receiving packets");
                State = ConnectionState.Error;
                await TriggerReconnectAsync();
                break;
            }
        }
    }
    
    private async Task HeartbeatAsync(CancellationToken ct)
    {
        // Receiver responds to pings, doesn't initiate
        // Monitor for ping timeout
        var lastPingTime = DateTime.UtcNow;
        var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        
        while (await timer.WaitForNextTickAsync(ct))
        {
            var elapsed = DateTime.UtcNow - lastPingTime;
            if (elapsed.TotalSeconds > 30)
            {
                _logger.LogWarning("No ping received from server for 30 seconds");
                State = ConnectionState.Error;
                await TriggerReconnectAsync();
                break;
            }
        }
    }
    
    private async Task TriggerReconnectAsync()
    {
        State = ConnectionState.Reconnecting;
        await DisconnectAsync();
        
        // Exponential backoff
        int backoffSeconds = 1;
        while (State == ConnectionState.Reconnecting)
        {
            _logger.LogInformation("Reconnecting in {Seconds} seconds...", backoffSeconds);
            await Task.Delay(TimeSpan.FromSeconds(backoffSeconds));
            
            try
            {
                await ConnectAsync(RemoteEndPoint.Address.ToString(), RemoteEndPoint.Port, _cachedPin);
                backoffSeconds = 1; // Reset on success
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Reconnection attempt failed");
                backoffSeconds = Math.Min(backoffSeconds * 2, 60);
            }
        }
    }
    
    public async Task DisconnectAsync()
    {
        State = ConnectionState.Disconnected;
        _cts?.Cancel();
        _stream?.Close();
        _client?.Close();
        _logger.LogInformation("Disconnected from broadcaster");
    }
}
```

### Video Processing Layer

#### IScreenCapturer Interface

```csharp
public interface IScreenCapturer
{
    Task<IReadOnlyList<MonitorInfo>> EnumerateMonitorsAsync();
    Task InitializeAsync(MonitorInfo monitor, int targetFps);
    event Action<CapturedFrame> FrameCaptured;
    Task StartCaptureAsync();
    Task StopCaptureAsync();
}

public class MonitorInfo
{
    public string DeviceName { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int RefreshRate { get; set; }
    public bool IsPrimary { get; set; }
}

public class CapturedFrame
{
    public IntPtr D3D11Texture { get; set; }  // ID3D11Texture2D*
    public int Width { get; set; }
    public int Height { get; set; }
    public long CaptureTimestamp { get; set; }
}
```

#### WgcCapturer Implementation (Windows Graphics Capture)

```csharp
public class WgcCapturer : IScreenCapturer
{
    private GraphicsCaptureSession _session;
    private Direct3D11CaptureFramePool _framePool;
    private GraphicsCaptureItem _captureItem;
    private IDirect3DDevice _device;
    
    public event Action<CapturedFrame> FrameCaptured;
    
    public async Task<IReadOnlyList<MonitorInfo>> EnumerateMonitorsAsync()
    {
        var monitors = new List<MonitorInfo>();
        
        foreach (var monitor in MonitorInfo.GetDisplays())
        {
            monitors.Add(new MonitorInfo
            {
                DeviceName = monitor.DeviceName,
                Width = monitor.Bounds.Width,
                Height = monitor.Bounds.Height,
                RefreshRate = monitor.RefreshRate,
                IsPrimary = monitor.IsPrimary
            });
        }
        
        return monitors;
    }
    
    public async Task InitializeAsync(MonitorInfo monitor, int targetFps)
    {
        // Initialize Direct3D11 device
        _device = Direct3D11Helper.CreateDevice();
        
        // Create capture item for monitor
        _captureItem = CaptureHelper.CreateItemForMonitor(monitor.Handle);
        
        // Create frame pool
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _device,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            _captureItem.Size);
        
        _framePool.FrameArrived += OnFrameArrived;
        
        // Create capture session
        _session = _framePool.CreateCaptureSession(_captureItem);
        _session.IsCursorCaptureEnabled = true;
    }
    
    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        using var frame = sender.TryGetNextFrame();
        if (frame == null) return;
        
        var capturedFrame = new CapturedFrame
        {
            D3D11Texture = frame.Surface.Texture,
            Width = frame.ContentSize.Width,
            Height = frame.ContentSize.Height,
            CaptureTimestamp = DateTime.UtcNow.Ticks
        };
        
        FrameCaptured?.Invoke(capturedFrame);
    }
    
    public Task StartCaptureAsync()
    {
        _session?.StartCapture();
        return Task.CompletedTask;
    }
    
    public Task StopCaptureAsync()
    {
        _session?.Close();
        _framePool?.Close();
        return Task.CompletedTask;
    }
}
```

#### IVideoEncoder Interface

```csharp
public interface IVideoEncoder
{
    Task InitializeAsync(int width, int height, int framerate, int bitrate, bool useHardware);
    Task<EncodedFrame> EncodeAsync(CapturedFrame frame, CancellationToken ct);
    bool IsHardwareAccelerated { get; }
    Task DisposeAsync();
}

public class EncodedFrame
{
    public byte[] Data { get; set; }
    public bool IsKeyframe { get; set; }
    public long Timestamp { get; set; }
    public int FrameNumber { get; set; }
}
```

#### MediaFoundationEncoder Implementation

```csharp
public class MediaFoundationEncoder : IVideoEncoder
{
    private IMFTransform _encoder;
    private IMFMediaType _inputType;
    private IMFMediaType _outputType;
    private int _frameNumber;
    
    public bool IsHardwareAccelerated { get; private set; }
    
    public async Task InitializeAsync(int width, int height, int framerate, int bitrate, bool useHardware)
    {
        MediaFoundation.Startup();
        
        // Try hardware encoders first
        if (useHardware)
        {
            IsHardwareAccelerated = TryInitializeHardwareEncoder(width, height, framerate, bitrate);
        }
        
        // Fallback to software encoder
        if (!IsHardwareAccelerated)
        {
            InitializeSoftwareEncoder(width, height, framerate, bitrate);
        }
    }
    
    private bool TryInitializeHardwareEncoder(int width, int height, int framerate, int bitrate)
    {
        try
        {
            // Try NVIDIA NVENC
            _encoder = MediaFoundation.CreateTransform(MFT_CATEGORY_VIDEO_ENCODER, 
                "NVIDIA Video Encoder");
            
            ConfigureEncoder(width, height, framerate, bitrate);
            return true;
        }
        catch
        {
            try
            {
                // Try Intel QuickSync
                _encoder = MediaFoundation.CreateTransform(MFT_CATEGORY_VIDEO_ENCODER, 
                    "Intel Quick Sync Video H.264 Encoder");
                
                ConfigureEncoder(width, height, framerate, bitrate);
                return true;
            }
            catch
            {
                try
                {
                    // Try AMD AMF
                    _encoder = MediaFoundation.CreateTransform(MFT_CATEGORY_VIDEO_ENCODER, 
                        "AMD AMF H.264 Encoder");
                    
                    ConfigureEncoder(width, height, framerate, bitrate);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }
    }
    
    private void ConfigureEncoder(int width, int height, int framerate, int bitrate)
    {
        // Configure input type (NV12 from GPU texture)
        _inputType = MediaFoundation.CreateMediaType();
        _inputType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType.Video);
        _inputType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat.NV12);
        _inputType.SetUINT64(MF_MT_FRAME_SIZE, MakeLong(width, height));
        _inputType.SetUINT64(MF_MT_FRAME_RATE, MakeLong(framerate, 1));
        _encoder.SetInputType(0, _inputType, 0);
        
        // Configure output type (H.264)
        _outputType = MediaFoundation.CreateMediaType();
        _outputType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType.Video);
        _outputType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat.H264);
        _outputType.SetUINT32(MF_MT_AVG_BITRATE, bitrate);
        _outputType.SetUINT64(MF_MT_FRAME_SIZE, MakeLong(width, height));
        _outputType.SetUINT64(MF_MT_FRAME_RATE, MakeLong(framerate, 1));
        _encoder.SetOutputType(0, _outputType, 0);
        
        _encoder.ProcessMessage(MFT_MESSAGE_COMMAND_START, IntPtr.Zero);
    }
    
    public async Task<EncodedFrame> EncodeAsync(CapturedFrame frame, CancellationToken ct)
    {
        // Create input sample from D3D11 texture
        var inputSample = MediaFoundation.CreateSampleFromTexture(frame.D3D11Texture);
        inputSample.SetSampleTime(frame.CaptureTimestamp);
        
        // Process input
        _encoder.ProcessInput(0, inputSample, 0);
        
        // Get output
        var outputBuffer = new MFTOutputDataBuffer();
        var status = _encoder.ProcessOutput(0, 1, outputBuffer, out var statusFlags);
        
        if (status == MF_E_TRANSFORM_NEED_MORE_INPUT)
        {
            return null; // Encoder needs more frames
        }
        
        var outputSample = outputBuffer.pSample;
        var mediaBuffer = outputSample.ConvertToContiguousBuffer();
        
        var data = new byte[mediaBuffer.GetCurrentLength()];
        mediaBuffer.CopyToBuffer(data, 0, data.Length);
        
        bool isKeyframe = outputSample.GetUINT32(MFSampleExtension_CleanPoint) == 1;
        
        return new EncodedFrame
        {
            Data = data,
            IsKeyframe = isKeyframe,
            Timestamp = frame.CaptureTimestamp,
            FrameNumber = _frameNumber++
        };
    }
    
    public async Task DisposeAsync()
    {
        _encoder?.ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, IntPtr.Zero);
        _encoder?.Dispose();
        MediaFoundation.Shutdown();
    }
}
```

#### IVideoDecoder Interface

```csharp
public interface IVideoDecoder
{
    Task InitializeAsync(int width, int height, int framerate);
    Task<DecodedFrame> DecodeAsync(byte[] encodedData, CancellationToken ct);
    bool IsHardwareAccelerated { get; }
    Task DisposeAsync();
}

public class DecodedFrame
{
    public WriteableBitmap Bitmap { get; set; }  // For WPF rendering
    public int Width { get; set; }
    public int Height { get; set; }
    public long DecodeTimestamp { get; set; }
}
```

#### MediaFoundationDecoder Implementation

```csharp
public class MediaFoundationDecoder : IVideoDecoder
{
    private IMFTransform _decoder;
    private IMFMediaType _inputType;
    private IMFMediaType _outputType;
    
    public bool IsHardwareAccelerated { get; private set; }
    
    public async Task InitializeAsync(int width, int height, int framerate)
    {
        MediaFoundation.Startup();
        
        // Try hardware decoders
        IsHardwareAccelerated = TryInitializeHardwareDecoder(width, height);
        
        if (!IsHardwareAccelerated)
        {
            InitializeSoftwareDecoder(width, height);
        }
    }
    
    private bool TryInitializeHardwareDecoder(int width, int height)
    {
        try
        {
            _decoder = MediaFoundation.CreateTransform(MFT_CATEGORY_VIDEO_DECODER,
                "Microsoft H264 Video Decoder");
            
            // Enable hardware acceleration
            var attributes = _decoder.GetAttributes();
            attributes.SetUINT32(MF_SA_D3D11_AWARE, 1);
            
            ConfigureDecoder(width, height);
            return true;
        }
        catch
        {
            return false;
        }
    }
    
    private void ConfigureDecoder(int width, int height)
    {
        // Input type: H.264
        _inputType = MediaFoundation.CreateMediaType();
        _inputType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType.Video);
        _inputType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat.H264);
        _decoder.SetInputType(0, _inputType, 0);
        
        // Output type: NV12 or RGB32
        _outputType = MediaFoundation.CreateMediaType();
        _outputType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType.Video);
        _outputType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat.RGB32);
        _outputType.SetUINT64(MF_MT_FRAME_SIZE, MakeLong(width, height));
        _decoder.SetOutputType(0, _outputType, 0);
        
        _decoder.ProcessMessage(MFT_MESSAGE_COMMAND_START, IntPtr.Zero);
    }
    
    public async Task<DecodedFrame> DecodeAsync(byte[] encodedData, CancellationToken ct)
    {
        // Create input sample
        var inputSample = MediaFoundation.CreateSample();
        var mediaBuffer = MediaFoundation.CreateMemoryBuffer(encodedData.Length);
        mediaBuffer.CopyFromBuffer(encodedData, 0, encodedData.Length);
        inputSample.AddBuffer(mediaBuffer);
        
        // Process input
        _decoder.ProcessInput(0, inputSample, 0);
        
        // Get output
        var outputBuffer = new MFTOutputDataBuffer();
        _decoder.ProcessOutput(0, 1, outputBuffer, out var statusFlags);
        
        var outputSample = outputBuffer.pSample;
        var outputMediaBuffer = outputSample.ConvertToContiguousBuffer();
        
        // Convert to WriteableBitmap for WPF
        var data = new byte[outputMediaBuffer.GetCurrentLength()];
        outputMediaBuffer.CopyToBuffer(data, 0, data.Length);
        
        var bitmap = new WriteableBitmap(_outputWidth, _outputHeight, 96, 96, 
            PixelFormats.Bgr32, null);
        
        bitmap.Lock();
        Marshal.Copy(data, 0, bitmap.BackBuffer, data.Length);
        bitmap.AddDirtyRect(new Int32Rect(0, 0, _outputWidth, _outputHeight));
        bitmap.Unlock();
        
        return new DecodedFrame
        {
            Bitmap = bitmap,
            Width = _outputWidth,
            Height = _outputHeight,
            DecodeTimestamp = DateTime.UtcNow.Ticks
        };
    }
    
    public async Task DisposeAsync()
    {
        _decoder?.ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, IntPtr.Zero);
        _decoder?.Dispose();
        MediaFoundation.Shutdown();
    }
}
```

### Validation Layer

#### ValidationService Class

```csharp
public class ValidationService
{
    private readonly ILogger<ValidationService> _logger;
    
    public ValidationResult ValidateIpAddress(string ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
            return ValidationResult.Failure("IP address cannot be empty");
        
        if (!IPAddress.TryParse(ipAddress, out var parsed))
            return ValidationResult.Failure("Invalid IPv4 address format");
        
        // Check for invalid addresses
        if (parsed.Equals(IPAddress.Any))
            return ValidationResult.Failure("Cannot use 0.0.0.0 as IP address");
        
        if (parsed.AddressFamily != AddressFamily.InterNetwork)
            return ValidationResult.Failure("Only IPv4 addresses are supported");
        
        // Check for multicast/broadcast
        var bytes = parsed.GetAddressBytes();
        if (bytes[0] >= 224)
            return ValidationResult.Failure("Cannot use multicast or broadcast address");
        
        return ValidationResult.Success();
    }
    
    public ValidationResult ValidatePort(int port)
    {
        if (port < 1024)
            return ValidationResult.Failure("Port must be 1024 or higher");
        
        if (port > 65535)
            return ValidationResult.Failure("Port must be 65535 or lower");
        
        return ValidationResult.Success();
    }
    
    public async Task<ValidationResult> ValidatePortAvailabilityAsync(int port, IPAddress bindAddress)
    {
        try
        {
            var listener = new TcpListener(bindAddress, port);
            listener.Start();
            listener.Stop();
            return ValidationResult.Success();
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return ValidationResult.Failure($"Port {port} is already in use");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking port availability");
            return ValidationResult.Failure($"Unable to validate port: {ex.Message}");
        }
    }
    
    public ValidationResult ValidatePin(string pin)
    {
        if (string.IsNullOrWhiteSpace(pin))
            return ValidationResult.Failure("PIN cannot be empty");
        
        if (pin.Length < 4)
            return ValidationResult.Failure("PIN must be at least 4 characters");
        
        if (pin.Length > 32)
            return ValidationResult.Failure("PIN must be 32 characters or less");
        
        return ValidationResult.Success();
    }
    
    public ValidationResult ValidateEncodingSettings(int bitrate, int framerate, int width, int height, 
        int maxWidth, int maxHeight)
    {
        if (bitrate < 500_000)
            return ValidationResult.Failure("Bitrate must be at least 500 Kbps");
        
        if (bitrate > 50_000_000)
            return ValidationResult.Failure("Bitrate must be 50 Mbps or less");
        
        if (!new[] { 15, 24, 30, 60 }.Contains(framerate))
            return ValidationResult.Failure("Framerate must be 15, 24, 30, or 60 fps");
        
        if (width > maxWidth || height > maxHeight)
            return ValidationResult.Failure($"Resolution cannot exceed source monitor resolution ({maxWidth}x{maxHeight})");
        
        return ValidationResult.Success();
    }
    
    public async Task<ValidationResult> ValidateNetworkReachabilityAsync(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            var connectTask = client.ConnectAsync(host, port);
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(3));
            
            var completedTask = await Task.WhenAny(connectTask, timeoutTask);
            
            if (completedTask == timeoutTask)
            {
                return ValidationResult.Failure($"Connection to {host}:{port} timed out");
            }
            
            if (connectTask.IsFaulted)
            {
                return ValidationResult.Failure($"Unable to reach {host}:{port}: {connectTask.Exception?.InnerException?.Message}");
            }
            
            return ValidationResult.Success();
        }
        catch (Exception ex)
        {
            return ValidationResult.Failure($"Network reachability check failed: {ex.Message}");
        }
    }
}

public class ValidationResult
{
    public bool IsValid { get; }
    public string ErrorMessage { get; }
    
    private ValidationResult(bool isValid, string errorMessage)
    {
        IsValid = isValid;
        ErrorMessage = errorMessage;
    }
    
    public static ValidationResult Success() => new(true, null);
    public static ValidationResult Failure(string error) => new(false, error);
}
```

### Settings and Configuration

#### AppSettings Model

```csharp
public class AppSettings
{
    public ApplicationMode LastMode { get; set; } = ApplicationMode.Broadcast;
    public BroadcastSettings Broadcast { get; set; } = new();
    public ReceiveSettings Receive { get; set; } = new();
    public WindowSettings Window { get; set; } = new();
    public LogSettings Logging { get; set; } = new();
}

public class BroadcastSettings
{
    public string NetworkInterfaceId { get; set; }
    public int Port { get; set; } = 9876;
    public string MonitorDeviceName { get; set; }
    public EncodingSettings Encoding { get; set; } = new();
    public string Pin { get; set; }
    public bool RequirePin { get; set; }
    public int MaxClients { get; set; } = 20;
    public List<string> BlockedIpAddresses { get; set; } = new();
}

public class EncodingSettings
{
    public int Bitrate { get; set; } = 5_000_000; // 5 Mbps
    public int Framerate { get; set; } = 30;
    public int Width { get; set; }
    public int Height { get; set; }
    public bool UseHardwareEncoding { get; set; } = true;
}

public class ReceiveSettings
{
    public string LastBroadcasterIp { get; set; }
    public int LastBroadcasterPort { get; set; } = 9876;
    public bool AutoReconnect { get; set; } = true;
    public bool UseHardwareDecoding { get; set; } = true;
}

public class WindowSettings
{
    public double Left { get; set; } = 100;
    public double Top { get; set; } = 100;
    public double Width { get; set; } = 1200;
    public double Height { get; set; } = 800;
    public bool Maximized { get; set; }
}

public class LogSettings
{
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;
    public bool EnableFileLogging { get; set; } = true;
    public int RetainedFileDays { get; set; } = 7;
}
```

#### SettingsService Class

```csharp
public class SettingsService
{
    private readonly string _settingsPath;
    private readonly ILogger<SettingsService> _logger;
    private AppSettings _currentSettings;
    
    public SettingsService(ILogger<SettingsService> logger)
    {
        _logger = logger;
        var appDataPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appFolder = Path.Combine(appDataPath, "LanScreenStreaming");
        Directory.CreateDirectory(appFolder);
        _settingsPath = Path.Combine(appFolder, "settings.json");
    }
    
    public async Task<AppSettings> LoadSettingsAsync()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                _logger.LogInformation("Settings file not found, using defaults");
                _currentSettings = new AppSettings();
                await SaveSettingsAsync(_currentSettings);
                return _currentSettings;
            }
            
            var json = await File.ReadAllTextAsync(_settingsPath);
            _currentSettings = JsonSerializer.Deserialize<AppSettings>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                WriteIndented = true
            });
            
            _logger.LogInformation("Settings loaded from {Path}", _settingsPath);
            return _currentSettings;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load settings, using defaults");
            _currentSettings = new AppSettings();
            return _currentSettings;
        }
    }
    
    public async Task SaveSettingsAsync(AppSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            
            await File.WriteAllTextAsync(_settingsPath, json);
            _currentSettings = settings;
            _logger.LogInformation("Settings saved to {Path}", _settingsPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save settings");
            throw;
        }
    }
    
    public AppSettings GetCurrentSettings() => _currentSettings;
    
    public async Task ResetToDefaultsAsync()
    {
        _logger.LogInformation("Resetting settings to defaults");
        await SaveSettingsAsync(new AppSettings());
    }
}
```

## Data Models

### Packet Serialization

```csharp
public class Packet
{
    public const ushort Magic = 0x4C53; // "LS"
    public const byte Version = 0x01;
    
    public PacketType Type { get; set; }
    public uint SequenceNumber { get; set; }
    public long Timestamp { get; set; }
    public byte[] Payload { get; set; }
    public uint Crc32 { get; set; }
}

public static class PacketSerializer
{
    private static uint _sequenceNumber;
    
    public static byte[] Serialize<T>(PacketType type, T payload)
    {
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var packet = new Packet
        {
            Type = type,
            SequenceNumber = Interlocked.Increment(ref _sequenceNumber),
            Timestamp = DateTime.UtcNow.Ticks,
            Payload = payloadBytes
        };
        
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        
        // Header
        writer.Write(Packet.Magic);
        writer.Write(Packet.Version);
        writer.Write((byte)packet.Type);
        writer.Write(packet.SequenceNumber);
        writer.Write(packet.Timestamp);
        writer.Write((uint)payloadBytes.Length);
        
        // Payload
        writer.Write(payloadBytes);
        
        // CRC32 (calculated over header + payload)
        var dataForCrc = ms.ToArray();
        var crc = Crc32.Compute(dataForCrc);
        writer.Write(crc);
        
        return ms.ToArray();
    }
    
    public static async Task<Packet> DeserializeAsync(NetworkStream stream, CancellationToken ct)
    {
        var headerBuffer = new byte[24]; // Fixed header size
        await stream.ReadExactlyAsync(headerBuffer, 0, 24, ct);
        
        using var ms = new MemoryStream(headerBuffer);
        using var reader = new BinaryReader(ms);
        
        // Validate magic
        var magic = reader.ReadUInt16();
        if (magic != Packet.Magic)
            throw new InvalidDataException($"Invalid packet magic: 0x{magic:X4}");
        
        var version = reader.ReadByte();
        if (version != Packet.Version)
            throw new InvalidDataException($"Unsupported packet version: {version}");
        
        var packet = new Packet
        {
            Type = (PacketType)reader.ReadByte(),
            SequenceNumber = reader.ReadUInt32(),
            Timestamp = reader.ReadInt64()
        };
        
        var payloadLength = reader.ReadUInt32();
        
        // Read payload
        packet.Payload = new byte[payloadLength];
        await stream.ReadExactlyAsync(packet.Payload, 0, (int)payloadLength, ct);
        
        // Read and validate CRC
        var crcBuffer = new byte[4];
        await stream.ReadExactlyAsync(crcBuffer, 0, 4, ct);
        var receivedCrc = BitConverter.ToUInt32(crcBuffer, 0);
        
        var dataForCrc = new byte[headerBuffer.Length + payloadLength];
        Array.Copy(headerBuffer, 0, dataForCrc, 0, headerBuffer.Length);
        Array.Copy(packet.Payload, 0, dataForCrc, headerBuffer.Length, payloadLength);
        
        var calculatedCrc = Crc32.Compute(dataForCrc);
        if (receivedCrc != calculatedCrc)
            throw new InvalidDataException("CRC validation failed");
        
        packet.Crc32 = receivedCrc;
        return packet;
    }
    
    public static T GetPayload<T>(this Packet packet)
    {
        return JsonSerializer.Deserialize<T>(packet.Payload);
    }
}
```

## User Interface

### View Structure

```
MainWindow
├── HeaderPanel (Mode Switcher)
├── ContentArea (ContentControl bound to CurrentView)
│   ├── BroadcastView
│   │   ├── ConfigurationPanel
│   │   │   ├── NetworkInterfaceSelector (ComboBox)
│   │   │   ├── MonitorSelector (ComboBox)
│   │   │   ├── PortInput (TextBox)
│   │   │   ├── EncodingSettingsPanel
│   │   │   │   ├── BitrateSlider
│   │   │   │   ├── FramerateComboBox
│   │   │   │   └── ResolutionComboBox
│   │   │   └── PinPanel
│   │   ├── ControlPanel
│   │   │   ├── StartBroadcastButton
│   │   │   └── StopBroadcastButton
│   │   ├── ClientListPanel (DataGrid)
│   │   │   └── Columns: IP, Connected Time, Status, Actions (Kick)
│   │   └── StatusPanel
│   │       ├── ServerEndpoint Display
│   │       └── Statistics (Clients, Uptime, Bitrate)
│   └── ReceiveView
│       ├── ConnectionPanel
│       │   ├── BroadcasterIpInput (TextBox)
│       │   ├── PortInput (TextBox)
│       │   ├── PinInput (PasswordBox)
│       │   ├── ConnectButton
│       │   └── DisconnectButton
│       ├── VideoDisplayPanel (Image or D3DImage)
│       ├── ControlsOverlay (in fullscreen)
│       │   ├── ConnectionStatusIndicator
│       │   ├── LatencyDisplay
│       │   ├── FramerateDisplay
│       │   └── ExitFullscreenButton
│       └── StatusBar
│           ├── ConnectionState
│           ├── Latency
│           └── Framerate
└── LogPanel (Collapsible)
    ├── LogFilterPanel
    │   ├── LevelFilter (CheckBoxes)
    │   └── SearchBox (TextBox)
    ├── LogList (ListView with virtualization)
    └── LogControlPanel
        ├── ExportButton
        ├── ClearButton
        └── AutoScrollToggle
```

### Dark Theme Resource Dictionary

```xaml
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    
    <!-- Color Palette (vMix-inspired) -->
    <Color x:Key="PrimaryBackgroundColor">#FF1E1E1E</Color>
    <Color x:Key="SecondaryBackgroundColor">#FF2D2D30</Color>
    <Color x:Key="TertiaryBackgroundColor">#FF3E3E42</Color>
    <Color x:Key="PrimaryForegroundColor">#FFF1F1F1</Color>
    <Color x:Key="SecondaryForegroundColor">#FFB0B0B0</Color>
    <Color x:Key="AccentColor">#FF007ACC</Color>
    <Color x:Key="AccentHoverColor">#FF1C97EA</Color>
    <Color x:Key="SuccessColor">#FF4EC9B0</Color>
    <Color x:Key="WarningColor">#FFFFD700</Color>
    <Color x:Key="ErrorColor">#FFF14C4C</Color>
    <Color x:Key="BorderColor">#FF404040</Color>
    
    <!-- Brushes -->
    <SolidColorBrush x:Key="PrimaryBackgroundBrush" Color="{StaticResource PrimaryBackgroundColor}"/>
    <SolidColorBrush x:Key="SecondaryBackgroundBrush" Color="{StaticResource SecondaryBackgroundColor}"/>
    <SolidColorBrush x:Key="TertiaryBackgroundBrush" Color="{StaticResource TertiaryBackgroundColor}"/>
    <SolidColorBrush x:Key="PrimaryForegroundBrush" Color="{StaticResource PrimaryForegroundColor}"/>
    <SolidColorBrush x:Key="SecondaryForegroundBrush" Color="{StaticResource SecondaryForegroundColor}"/>
    <SolidColorBrush x:Key="AccentBrush" Color="{StaticResource AccentColor}"/>
    <SolidColorBrush x:Key="SuccessBrush" Color="{StaticResource SuccessColor}"/>
    <SolidColorBrush x:Key="WarningBrush" Color="{StaticResource WarningColor}"/>
    <SolidColorBrush x:Key="ErrorBrush" Color="{StaticResource ErrorColor}"/>
    <SolidColorBrush x:Key="BorderBrush" Color="{StaticResource BorderColor}"/>
    
    <!-- Base Styles -->
    <Style TargetType="Window">
        <Setter Property="Background" Value="{StaticResource PrimaryBackgroundBrush}"/>
        <Setter Property="Foreground" Value="{StaticResource PrimaryForegroundBrush}"/>
    </Style>
    
    <Style TargetType="Button">
        <Setter Property="Background" Value="{StaticResource AccentBrush}"/>
        <Setter Property="Foreground" Value="{StaticResource PrimaryForegroundBrush}"/>
        <Setter Property="BorderThickness" Value="0"/>
        <Setter Property="Padding" Value="12,6"/>
        <Setter Property="FontSize" Value="14"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="Button">
                    <Border Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            CornerRadius="3">
                        <ContentPresenter HorizontalAlignment="Center" 
                                          VerticalAlignment="Center"
                                          Margin="{TemplateBinding Padding}"/>
                    </Border>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
        <Style.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
                <Setter Property="Background" Value="{StaticResource AccentHoverColor}"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
                <Setter Property="Opacity" Value="0.5"/>
                <Setter Property="Cursor" Value="Arrow"/>
            </Trigger>
        </Style.Triggers>
    </Style>
    
    <Style TargetType="TextBox">
        <Setter Property="Background" Value="{StaticResource TertiaryBackgroundBrush}"/>
        <Setter Property="Foreground" Value="{StaticResource PrimaryForegroundBrush}"/>
        <Setter Property="BorderBrush" Value="{StaticResource BorderBrush}"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="Padding" Value="8,6"/>
        <Setter Property="FontSize" Value="14"/>
    </Style>
    
    <Style TargetType="ComboBox">
        <Setter Property="Background" Value="{StaticResource TertiaryBackgroundBrush}"/>
        <Setter Property="Foreground" Value="{StaticResource PrimaryForegroundBrush}"/>
        <Setter Property="BorderBrush" Value="{StaticResource BorderBrush}"/>
        <Setter Property="Padding" Value="8,6"/>
        <Setter Property="FontSize" Value="14"/>
    </Style>
    
    <!-- Connection Status Indicator -->
    <Style x:Key="ConnectionStatusStyle" TargetType="Border">
        <Setter Property="Width" Value="12"/>
        <Setter Property="Height" Value="12"/>
        <Setter Property="CornerRadius" Value="6"/>
        <Setter Property="Margin" Value="0,0,8,0"/>
        <Style.Triggers>
            <DataTrigger Binding="{Binding ConnectionState}" Value="Connected">
                <Setter Property="Background" Value="{StaticResource SuccessBrush}"/>
            </DataTrigger>
            <DataTrigger Binding="{Binding ConnectionState}" Value="Reconnecting">
                <Setter Property="Background" Value="{StaticResource WarningBrush}"/>
            </DataTrigger>
            <DataTrigger Binding="{Binding ConnectionState}" Value="Error">
                <Setter Property="Background" Value="{StaticResource ErrorBrush}"/>
            </DataTrigger>
        </Style.Triggers>
    </Style>
    
</ResourceDictionary>
```

### BroadcastViewModel Example

```csharp
public partial class BroadcastViewModel : ObservableObject
{
    private readonly StreamServer _streamServer;
    private readonly IScreenCapturer _screenCapturer;
    private readonly IVideoEncoder _encoder;
    private readonly ValidationService _validation;
    private readonly SettingsService _settings;
    private readonly ILogger<BroadcastViewModel> _logger;
    
    [ObservableProperty]
    private ObservableCollection<NetworkInterfaceInfo> _networkInterfaces = new();
    
    [ObservableProperty]
    private NetworkInterfaceInfo _selectedNetworkInterface;
    
    [ObservableProperty]
    private ObservableCollection<MonitorInfo> _monitors = new();
    
    [ObservableProperty]
    private MonitorInfo _selectedMonitor;
    
    [ObservableProperty]
    private int _port = 9876;
    
    [ObservableProperty]
    private string _pin;
    
    [ObservableProperty]
    private int _bitrate = 5_000_000;
    
    [ObservableProperty]
    private int _framerate = 30;
    
    [ObservableProperty]
    private bool _isBroadcasting;
    
    [ObservableProperty]
    private string _serverEndpoint;
    
    [ObservableProperty]
    private ObservableCollection<ClientInfo> _connectedClients = new();
    
    public BroadcastViewModel(
        StreamServer streamServer,
        IScreenCapturer screenCapturer,
        IVideoEncoder encoder,
        ValidationService validation,
        SettingsService settings,
        ILogger<BroadcastViewModel> logger)
    {
        _streamServer = streamServer;
        _screenCapturer = screenCapturer;
        _encoder = encoder;
        _validation = validation;
        _settings = settings;
        _logger = logger;
    }
    
    public async Task InitializeAsync()
    {
        await LoadNetworkInterfacesAsync();
        await LoadMonitorsAsync();
        await LoadSettingsAsync();
    }
    
    [RelayCommand(CanExecute = nameof(CanStartBroadcast))]
    private async Task StartBroadcastAsync()
    {
        try
        {
            // Validate settings
            var ipValidation = _validation.ValidateIpAddress(SelectedNetworkInterface.IpAddress);
            if (!ipValidation.IsValid)
            {
                ShowError(ipValidation.ErrorMessage);
                return;
            }
            
            var portValidation = _validation.ValidatePort(Port);
            if (!portValidation.IsValid)
            {
                ShowError(portValidation.ErrorMessage);
                return;
            }
            
            var portAvailability = await _validation.ValidatePortAvailabilityAsync(Port, 
                IPAddress.Parse(SelectedNetworkInterface.IpAddress));
            if (!portAvailability.IsValid)
            {
                ShowError(portAvailability.ErrorMessage);
                return;
            }
            
            // Initialize screen capture
            await _screenCapturer.InitializeAsync(SelectedMonitor, Framerate);
            _screenCapturer.FrameCaptured += OnFrameCaptured;
            
            // Initialize encoder
            await _encoder.InitializeAsync(
                SelectedMonitor.Width,
                SelectedMonitor.Height,
                Framerate,
                Bitrate,
                useHardware: true);
            
            // Start server
            await _streamServer.StartAsync(
                IPAddress.Parse(SelectedNetworkInterface.IpAddress),
                Port,
                Pin);
            
            // Start capture
            await _screenCapturer.StartCaptureAsync();
            
            IsBroadcasting = true;
            ServerEndpoint = $"{SelectedNetworkInterface.IpAddress}:{Port}";
            
            _logger.LogInformation("Broadcasting started on {Endpoint}", ServerEndpoint);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start broadcast");
            ShowError($"Failed to start broadcast: {ex.Message}");
        }
    }
    
    private bool CanStartBroadcast() =>
        !IsBroadcasting &&
        SelectedNetworkInterface != null &&
        SelectedMonitor != null;
    
    [RelayCommand(CanExecute = nameof(CanStopBroadcast))]
    private async Task StopBroadcastAsync()
    {
        try
        {
            await _screenCapturer.StopCaptureAsync();
            await _streamServer.StopAsync();
            await _encoder.DisposeAsync();
            
            IsBroadcasting = false;
            ServerEndpoint = null;
            ConnectedClients.Clear();
            
            _logger.LogInformation("Broadcasting stopped");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping broadcast");
        }
    }
    
    private bool CanStopBroadcast() => IsBroadcasting;
    
    [RelayCommand]
    private async Task KickClientAsync(ClientInfo client)
    {
        await _streamServer.SessionManager.DisconnectSessionAsync(client.SessionId, "Kicked by broadcaster");
        ConnectedClients.Remove(client);
        _logger.LogInformation("Kicked client: {ClientIP}", client.IpAddress);
    }
    
    private async void OnFrameCaptured(CapturedFrame frame)
    {
        try
        {
            var encodedFrame = await _encoder.EncodeAsync(frame, CancellationToken.None);
            if (encodedFrame != null)
            {
                var packet = new VideoFramePacket
                {
                    CaptureTimestamp = frame.CaptureTimestamp,
                    IsKeyframe = encodedFrame.IsKeyframe,
                    FrameNumber = encodedFrame.FrameNumber,
                    EncodedData = encodedFrame.Data
                };
                
                await _streamServer.BroadcastFrameAsync(packet);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing captured frame");
        }
    }
}
```

### ReceiveViewModel Example

```csharp
public partial class ReceiveViewModel : ObservableObject
{
    private readonly StreamClient _streamClient;
    private readonly IVideoDecoder _decoder;
    private readonly ValidationService _validation;
    private readonly ILogger<ReceiveViewModel> _logger;
    
    [ObservableProperty]
    private string _broadcasterIp;
    
    [ObservableProperty]
    private int _port = 9876;
    
    [ObservableProperty]
    private string _pin;
    
    [ObservableProperty]
    private bool _isConnected;
    
    [ObservableProperty]
    private ConnectionState _connectionState;
    
    [ObservableProperty]
    private WriteableBitmap _videoFrame;
    
    [ObservableProperty]
    private long _latencyMs;
    
    [ObservableProperty]
    private int _currentFramerate;
    
    [ObservableProperty]
    private bool _isFullscreen;
    
    public ReceiveViewModel(
        StreamClient streamClient,
        IVideoDecoder decoder,
        ValidationService validation,
        ILogger<ReceiveViewModel> logger)
    {
        _streamClient = streamClient;
        _decoder = decoder;
        _validation = validation;
        _logger = logger;
        
        _streamClient.FrameReceived += OnFrameReceived;
    }
    
    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        try
        {
            // Validate inputs
            var ipValidation = _validation.ValidateIpAddress(BroadcasterIp);
            if (!ipValidation.IsValid)
            {
                ShowError(ipValidation.ErrorMessage);
                return;
            }
            
            var portValidation = _validation.ValidatePort(Port);
            if (!portValidation.IsValid)
            {
                ShowError(portValidation.ErrorMessage);
                return;
            }
            
            var pinValidation = _validation.ValidatePin(Pin);
            if (!pinValidation.IsValid)
            {
                ShowError(pinValidation.ErrorMessage);
                return;
            }
            
            // Check reachability
            var reachability = await _validation.ValidateNetworkReachabilityAsync(BroadcasterIp, Port);
            if (!reachability.IsValid)
            {
                ShowError(reachability.ErrorMessage);
                return;
            }
            
            // Connect
            await _streamClient.ConnectAsync(BroadcasterIp, Port, Pin);
            
            IsConnected = true;
            ConnectionState = _streamClient.State;
            
            _logger.LogInformation("Connected to broadcaster at {IP}:{Port}", BroadcasterIp, Port);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to broadcaster");
            ShowError($"Connection failed: {ex.Message}");
        }
    }
    
    private bool CanConnect() => !IsConnected && !string.IsNullOrWhiteSpace(BroadcasterIp);
    
    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        await _streamClient.DisconnectAsync();
        IsConnected = false;
        VideoFrame = null;
        _logger.LogInformation("Disconnected from broadcaster");
    }
    
    private bool CanDisconnect() => IsConnected;
    
    [RelayCommand]
    private void ToggleFullscreen()
    {
        IsFullscreen = !IsFullscreen;
    }
    
    private void OnFrameReceived(DecodedFrame frame)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            VideoFrame = frame.Bitmap;
            
            // Calculate latency
            var now = DateTime.UtcNow.Ticks;
            var captureTime = frame.DecodeTimestamp; // From packet
            LatencyMs = (now - captureTime) / TimeSpan.TicksPerMillisecond;
        });
    }
}
```

### LogViewModel Example

```csharp
public partial class LogViewModel : ObservableObject
{
    private readonly LoggingService _loggingService;
    private readonly ObservableCollection<LogEntry> _allLogs = new();
    
    [ObservableProperty]
    private ObservableCollection<LogEntry> _filteredLogs = new();
    
    [ObservableProperty]
    private string _searchText;
    
    [ObservableProperty]
    private bool _showVerbose = false;
    
    [ObservableProperty]
    private bool _showDebug = false;
    
    [ObservableProperty]
    private bool _showInformation = true;
    
    [ObservableProperty]
    private bool _showWarning = true;
    
    [ObservableProperty]
    private bool _showError = true;
    
    [ObservableProperty]
    private bool _autoScroll = true;
    
    public LogViewModel(LoggingService loggingService)
    {
        _loggingService = loggingService;
        _loggingService.LogEntryAdded += OnLogEntryAdded;
    }
    
    partial void OnSearchTextChanged(string value) => ApplyFilters();
    partial void OnShowVerboseChanged(bool value) => ApplyFilters();
    partial void OnShowDebugChanged(bool value) => ApplyFilters();
    partial void OnShowInformationChanged(bool value) => ApplyFilters();
    partial void OnShowWarningChanged(bool value) => ApplyFilters();
    partial void OnShowErrorChanged(bool value) => ApplyFilters();
    
    private void OnLogEntryAdded(LogEntry entry)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            _allLogs.Add(entry);
            
            // Limit to 500 entries
            while (_allLogs.Count > 500)
            {
                _allLogs.RemoveAt(0);
            }
            
            ApplyFilters();
        });
    }
    
    private void ApplyFilters()
    {
        var filtered = _allLogs.AsEnumerable();
        
        // Level filter
        filtered = filtered.Where(log =>
            (log.Level == LogLevel.Verbose && ShowVerbose) ||
            (log.Level == LogLevel.Debug && ShowDebug) ||
            (log.Level == LogLevel.Information && ShowInformation) ||
            (log.Level == LogLevel.Warning && ShowWarning) ||
            (log.Level == LogLevel.Error && ShowError));
        
        // Text search
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            filtered = filtered.Where(log =>
                log.Message.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        }
        
        FilteredLogs = new ObservableCollection<LogEntry>(filtered);
    }
    
    [RelayCommand]
    private async Task ExportLogsAsync()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Text Files (*.txt)|*.txt|All Files (*.*)|*.*",
            FileName = $"logs_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };
        
        if (dialog.ShowDialog() == true)
        {
            var lines = FilteredLogs.Select(log =>
                $"[{log.Timestamp:yyyy-MM-dd HH:mm:ss}] [{log.Level}] {log.Message}");
            
            await File.WriteAllLinesAsync(dialog.FileName, lines);
        }
    }
    
    [RelayCommand]
    private void ClearLogs()
    {
        _allLogs.Clear();
        FilteredLogs.Clear();
    }
}
```

## Error Handling

### Exception Handling Strategy

**Network Exceptions**
- `SocketException`: Log, update connection state, trigger reconnect
- `IOException`: Log, close connection, trigger reconnect
- `TimeoutException`: Log as warning, continue or retry based on context

**Encoding/Decoding Exceptions**
- Media Foundation errors: Log, attempt recovery, fall back to software if hardware fails
- Out-of-memory: Log critical, reduce quality settings, notify user

**Validation Exceptions**
- User input errors: Display user-friendly message, prevent operation
- Configuration errors: Load defaults, log warning

**Application Exceptions**
- Unhandled exceptions: Log with full stack trace, display error dialog, offer restart

### Error Recovery Patterns

1. **Transient Network Errors**: Automatic retry with exponential backoff
2. **Hardware Acceleration Failure**: Fallback to software processing
3. **Connection Lost**: Auto-reconnect with user notification
4. **Resource Exhaustion**: Reduce quality, drop frames, log warnings
5. **Fatal Errors**: Graceful shutdown, save state, error reporting

## Correctness Properties

### Property-Based Testing Applicability Assessment

**PBT is NOT appropriate for the majority of this application** because:

1. **Infrastructure as Code (IaC)**: The networking layer (TCP server/client, connection management) is declarative configuration and setup, not pure functions with testable input/output properties
2. **External Hardware Dependencies**: Screen capture (Windows Graphics Capture, DXGI), GPU encoding/decoding (Media Foundation, NVENC, QuickSync) are external service integrations whose behavior doesn't meaningfully vary with our input
3. **UI Rendering**: WPF views, controls, and layout are visual rendering concerns not suitable for PBT
4. **Side-Effect Operations**: Network I/O, video processing, GPU operations are all side-effect-heavy operations without pure functional properties

**Alternative Testing Strategies for This Application**:
- **Snapshot/Schema Validation**: For network protocol packets and settings files
- **Mock-Based Unit Tests**: For service layer logic with mocked dependencies
- **Integration Tests**: For end-to-end network communication, video pipeline, multi-client scenarios
- **Performance Tests**: For latency, framerate, CPU usage measurements
- **Manual Testing**: For UI/UX, connection reliability, and real-world performance

### Limited PBT Scope: Configuration Serialization

There is **ONE area where PBT IS appropriate**: Configuration serialization round-trip testing (Requirement 27.4).

*A property is a characteristic or behavior that should hold true across all valid executions of a system—essentially, a formal statement about what the system should do. Properties serve as the bridge between human-readable specifications and machine-verifiable correctness guarantees.*

### Property 1: Configuration Round-Trip Preservation

**For any** valid AppSettings object with any combination of field values (including nulls, defaults, edge cases), serializing to JSON and then deserializing back **SHALL** produce an equivalent object with all fields preserved.

**Validates: Requirements 27.4**

**Rationale**: This property tests that our data model (AppSettings, BroadcastSettings, EncodingSettings, etc.) is correctly designed for serialization. It verifies:
- All properties have appropriate JSON converters
- Null handling is correct
- Default values are preserved
- Nested objects serialize correctly
- Collections serialize correctly
- Edge case values (min/max integers, empty strings, special characters) round-trip successfully

**Test Implementation**: Generate random AppSettings objects with varying field values and verify:
```csharp
// For any valid AppSettings object:
var original = GenerateRandomAppSettings();
var json = JsonSerializer.Serialize(original);
var deserialized = JsonSerializer.Deserialize<AppSettings>(json);

// The deserialized object should be equivalent to the original
deserialized.Should().BeEquivalentTo(original);
```

### Property 2: Configuration Validation Enforcement

**For any** configuration object with invalid field values (out-of-range ports, invalid IP addresses, invalid bitrates), attempting to apply those settings **SHALL** be rejected with descriptive validation errors.

**Validates: Requirements 27.5, 3.1-3.6, 5.2-5.4**

**Rationale**: This property tests that validation rules are consistently enforced across all configuration inputs. Random generation of invalid configurations ensures edge cases are covered.

**Test Implementation**: Generate random invalid configurations and verify validation catches them:
```csharp
// For any configuration with invalid port:
var invalidConfig = GenerateConfigWithInvalidPort(); // port < 1024 or > 65535
var result = validationService.ValidatePort(invalidConfig.Port);
result.IsValid.Should().BeFalse();

// For any configuration with invalid IP:
var invalidConfig = GenerateConfigWithInvalidIp(); // malformed, 0.0.0.0, multicast, etc.
var result = validationService.ValidateIpAddress(invalidConfig.IpAddress);
result.IsValid.Should().BeFalse();
```

### Property Reflection

**Property 1 (Configuration Round-Trip)** and **Property 2 (Validation Enforcement)** are complementary and non-redundant:
- Property 1 tests that VALID configurations serialize/deserialize correctly
- Property 2 tests that INVALID configurations are rejected

Both provide unique validation value and should be retained.

## Testing Strategy

### Unit Testing

**Focus Areas**:
- Validation logic (IP, port, PIN, encoding settings)
- Packet serialization/deserialization
- Connection state transitions
- Settings persistence (example-based tests for basic cases)
- ViewModel command logic

**Testing Framework**: xUnit with FluentAssertions

### Property-Based Testing

**Framework**: FsCheck or Hedgehog (for C#)

**Configuration**:
- **Minimum 100 iterations per property test** (due to randomization)
- Each property test must reference its design document property
- Tag format: `[Trait("Feature", "lan-screen-streaming-wpf")]` and `[Trait("Property", "Property 1: Configuration Round-Trip Preservation")]`

**Property Tests to Implement**:

1. **Property 1: Configuration Round-Trip Preservation**
   - Generate random AppSettings objects with varying field values
   - Test cases should include: nulls, defaults, min/max values, empty collections, nested objects
   - Verify: `Serialize(obj) |> Deserialize === obj`
   - Tag: `Feature: lan-screen-streaming-wpf, Property 1: Configuration Round-Trip Preservation`

2. **Property 2: Configuration Validation Enforcement**
   - Generate random invalid configurations (ports <1024 or >65535, malformed IPs, invalid bitrates)
   - Verify: `Validate(invalidConfig).IsValid === false`
   - Tag: `Feature: lan-screen-streaming-wpf, Property 2: Configuration Validation Enforcement`

**Example Property Test Implementation**:

```csharp
using FsCheck;
using FsCheck.Xunit;

public class ConfigurationPropertyTests
{
    [Property(MaxTest = 100)]
    [Trait("Feature", "lan-screen-streaming-wpf")]
    [Trait("Property", "Property 1: Configuration Round-Trip Preservation")]
    public Property ConfigurationRoundTrip_PreservesAllFields()
    {
        return Prop.ForAll(
            GenerateRandomAppSettings(),
            settings =>
            {
                // Serialize
                var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions 
                { 
                    WriteIndented = true 
                });
                
                // Deserialize
                var deserialized = JsonSerializer.Deserialize<AppSettings>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
                
                // Verify equivalence
                deserialized.Should().BeEquivalentTo(settings);
                return true;
            });
    }
    
    [Property(MaxTest = 100)]
    [Trait("Feature", "lan-screen-streaming-wpf")]
    [Trait("Property", "Property 2: Configuration Validation Enforcement")]
    public Property ValidationRejectsInvalidPorts()
    {
        var validator = new ValidationService(NullLogger<ValidationService>.Instance);
        
        return Prop.ForAll(
            Arb.Generate<int>().Where(p => p < 1024 || p > 65535),
            invalidPort =>
            {
                var result = validator.ValidatePort(invalidPort);
                return result.IsValid == false;
            });
    }
    
    // Generator for random valid AppSettings
    private static Arbitrary<AppSettings> GenerateRandomAppSettings()
    {
        return Arb.From(
            from port in Gen.Choose(1024, 65535)
            from bitrate in Gen.Choose(500_000, 50_000_000)
            from framerate in Gen.Elements(15, 24, 30, 60)
            from width in Gen.Choose(640, 3840)
            from height in Gen.Choose(480, 2160)
            from pin in Gen.Elements("1234", "password", "test123", null)
            from requirePin in Arb.Generate<bool>()
            from maxClients in Gen.Choose(1, 20)
            select new AppSettings
            {
                Broadcast = new BroadcastSettings
                {
                    Port = port,
                    Pin = pin,
                    RequirePin = requirePin,
                    MaxClients = maxClients,
                    Encoding = new EncodingSettings
                    {
                        Bitrate = bitrate,
                        Framerate = framerate,
                        Width = width,
                        Height = height,
                        UseHardwareEncoding = true
                    }
                },
                Receive = new ReceiveSettings
                {
                    LastBroadcasterPort = port,
                    AutoReconnect = true,
                    UseHardwareDecoding = true
                }
            });
    }
}
```

**Example Unit Tests**:

```csharp
public class ValidationServiceTests
{
    private readonly ValidationService _validator = new(NullLogger<ValidationService>.Instance);
    
    [Theory]
    [InlineData("192.168.1.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("256.1.1.1", false)]
    [InlineData("invalid", false)]
    public void ValidateIpAddress_ReturnsExpectedResult(string ip, bool expectedValid)
    {
        var result = _validator.ValidateIpAddress(ip);
        result.IsValid.Should().Be(expectedValid);
    }
    
    [Theory]
    [InlineData(1024, true)]
    [InlineData(9876, true)]
    [InlineData(65535, true)]
    [InlineData(1023, false)]
    [InlineData(65536, false)]
    public void ValidatePort_ReturnsExpectedResult(int port, bool expectedValid)
    {
        var result = _validator.ValidatePort(port);
        result.IsValid.Should().Be(expectedValid);
    }
}

public class PacketSerializerTests
{
    [Fact]
    public void SerializeDeserialize_RoundTrip_PreservesData()
    {
        var original = new HelloPacket
        {
            ClientVersion = "1.0.0",
            ClientName = "TestClient",
            MaxResolutionWidth = 1920,
            MaxResolutionHeight = 1080
        };
        
        var serialized = PacketSerializer.Serialize(PacketType.Hello, original);
        
        using var ms = new MemoryStream(serialized);
        var deserialized = PacketSerializer.DeserializeAsync(ms, CancellationToken.None).Result;
        
        var payload = deserialized.GetPayload<HelloPacket>();
        
        payload.ClientVersion.Should().Be(original.ClientVersion);
        payload.ClientName.Should().Be(original.ClientName);
        payload.MaxResolutionWidth.Should().Be(original.MaxResolutionWidth);
        payload.MaxResolutionHeight.Should().Be(original.MaxResolutionHeight);
    }
}
```

### Integration Testing

**Focus Areas**:
- End-to-end network communication
- Screen capture initialization
- Encoder/decoder pipelines
- Multi-client broadcasting

**Example Integration Tests**:

```csharp
public class StreamServerClientIntegrationTests
{
    [Fact]
    public async Task ServerClient_ConnectAndStream_Success()
    {
        // Arrange
        var server = CreateStreamServer();
        var client = CreateStreamClient();
        
        await server.StartAsync(IPAddress.Loopback, 9876, "1234");
        
        // Act
        await client.ConnectAsync("127.0.0.1", 9876, "1234");
        
        // Assert
        client.State.Should().Be(ConnectionState.Streaming);
        server.SessionManager.ActiveSessions.Should().HaveCount(1);
        
        // Cleanup
        await client.DisconnectAsync();
        await server.StopAsync();
    }
    
    [Fact]
    public async Task Server_MultipleClients_BroadcastsToAll()
    {
        // Arrange
        var server = CreateStreamServer();
        var client1 = CreateStreamClient();
        var client2 = CreateStreamClient();
        
        await server.StartAsync(IPAddress.Loopback, 9876, "1234");
        await client1.ConnectAsync("127.0.0.1", 9876, "1234");
        await client2.ConnectAsync("127.0.0.1", 9876, "1234");
        
        var client1Received = new TaskCompletionSource<bool>();
        var client2Received = new TaskCompletionSource<bool>();
        
        client1.FrameReceived += _ => client1Received.SetResult(true);
        client2.FrameReceived += _ => client2Received.SetResult(true);
        
        // Act
        var frame = CreateTestFrame();
        await server.BroadcastFrameAsync(frame);
        
        // Assert
        await Task.WhenAll(
            client1Received.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            client2Received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        
        // Cleanup
        await client1.DisconnectAsync();
        await client2.DisconnectAsync();
        await server.StopAsync();
    }
}
```

### Property-Based Testing (Not Applicable)

This application is primarily focused on:
- Infrastructure/networking (TCP server/client, connection management)
- UI rendering and user interactions
- Hardware interfacing (screen capture, GPU encoding/decoding)
- External service integration (Media Foundation, Windows Graphics Capture)

These areas are **NOT appropriate for property-based testing** because:
1. The code is not pure functions with clear input/output behavior
2. Much of the behavior depends on external system state (network, hardware, OS APIs)
3. Testing requires real hardware resources and system integration
4. The application is side-effect heavy (network I/O, GPU operations, UI updates)

**Alternative Testing Strategies**:
- **Snapshot/Schema validation**: For settings serialization, validate JSON schema
- **Mock-based unit tests**: For testing service layer logic with mocked dependencies
- **Integration tests**: For end-to-end network communication and video pipeline
- **Manual testing**: For UI/UX, latency, and performance characteristics

The only component where property-based testing **might** apply is settings serialization, but even there, schema validation and example-based tests are more practical.

### Performance Testing

**Latency Measurement**:
- Embed capture timestamp in video packets
- Measure end-to-end glass-to-glass latency
- Target: ≤150ms at 1080p 30fps

**Framerate Monitoring**:
- Track actual vs. target framerate
- Count dropped frames
- Alert if dropped frame rate exceeds 5%

**Resource Usage**:
- Monitor CPU usage (target <15%)
- Monitor GPU usage
- Monitor memory usage (detect leaks)
- Monitor network bandwidth

**Load Testing**:
- Test with 20 concurrent clients
- Verify per-client queuing and isolation
- Test bandwidth saturation scenarios

## Deployment and Distribution

### Build Configuration

- **Target Framework**: .NET 8.0-windows
- **Platform**: x64 (for GPU acceleration)
- **Output Type**: WinExe (Windows application)
- **Self-Contained**: Yes (includes .NET runtime)

### Dependencies

- **CommunityToolkit.Mvvm**: 8.2+
- **Microsoft.Extensions.Hosting**: 8.0+
- **Microsoft.Extensions.DependencyInjection**: 8.0+
- **Serilog**: 3.1+
- **Serilog.Sinks.File**: 5.0+
- **System.Text.Json**: 8.0+
- **SharpDX** or **Vortice.Windows**: For Direct3D11 interop
- **FFmpeg.AutoGen** (optional): For software encoding fallback

### Installation Package

- **Installer**: WiX Toolset or Inno Setup
- **Firewall Rule**: Prompt for Windows Firewall exception during installation
- **Prerequisites**: .NET 8 Runtime (if not self-contained)
- **Uninstaller**: Clean removal of settings and logs

## Future Enhancements

1. **Audio Streaming**: Add audio capture and streaming alongside video
2. **Remote Control**: Allow receiver to send keyboard/mouse input back to broadcaster
3. **Recording**: Add ability to record streams to disk
4. **Quality Presets**: Predefined quality profiles (Low/Medium/High/Ultra)
5. **Bandwidth Adaptation**: Automatic bitrate adjustment based on network conditions
6. **Multi-Monitor Broadcasting**: Stream multiple monitors simultaneously
7. **Encryption**: TLS/SSL encryption for secure streaming
8. **Cloud Relay**: Optional relay server for NAT traversal
9. **Mobile Clients**: iOS/Android receiver apps

---

**Document Version**: 1.0  
**Last Updated**: 2024  
**Author**: AI Assistant (Kiro)
