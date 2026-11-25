# Implementation Plan: LAN Screen Streaming WPF Application

## Overview

This implementation plan breaks down the LAN Screen Streaming WPF application into discrete, testable tasks following a layered architecture approach. The application is built with .NET 8, WPF, and follows MVVM patterns with dependency injection. The implementation progresses from infrastructure setup through core services to UI integration, with property-based testing for configuration serialization.

**Technology Stack**: .NET 8, WPF, CommunityToolkit.Mvvm, Serilog, Media Foundation, Windows Graphics Capture, System.Text.Json, FsCheck

**Key Architecture**: MVVM with DI, custom binary protocol, hardware-accelerated video pipeline, per-client bounded queues, auto-reconnect with exponential backoff

## Tasks

- [ ] 1. Project setup and core infrastructure
  - [-] 1.1 Create WPF .NET 8 solution with dependency injection
    - Create solution structure: `LanScreenStreaming.sln`, `LanScreenStreaming.App` (WPF), `LanScreenStreaming.Core` (services/models), `LanScreenStreaming.Tests` (unit tests)
    - Install NuGet packages: `Microsoft.Extensions.Hosting`, `Microsoft.Extensions.DependencyInjection`, `CommunityToolkit.Mvvm`, `Serilog`, `Serilog.Sinks.File`, `System.Text.Json`
    - Configure `App.xaml.cs` with `IHost` and DI container
    - Register services as singletons: logging, validation, settings
    - _Requirements: 26.6_

  - [ ] 1.2 Implement Serilog structured logging with in-memory sink
    - Create `InMemoryLogSink` class implementing `ILogEventSink` with circular buffer (500 entries)
    - Configure Serilog with file sink (daily rotation, 7-day retention) and in-memory sink
    - Set log levels: Debug minimum, structured format with timestamp/level/component
    - Add logging service registration to DI container
    - _Requirements: 19.1-19.5, 30.1_

  - [x] 1.3 Define data models for settings and configuration
    - Create `AppSettings`, `BroadcastSettings`, `ReceiveSettings`, `EncodingSettings`, `WindowSettings`, `LogSettings` classes
    - Add properties with default values: port (9876), bitrate (5 Mbps), framerate (30), max clients (20)
    - Add JSON attributes for serialization compatibility
    - _Requirements: 22.2, 27.1-27.3_

  - [ ]* 1.4 Write property test for configuration round-trip preservation
    - **Property 1: Configuration Round-Trip Preservation**
    - **Validates: Requirements 27.4**
    - Install `FsCheck` or `FsCheck.Xunit` NuGet package
    - Create `ConfigurationPropertyTests` class with FsCheck generators for valid `AppSettings` objects
    - Implement property test: serialize to JSON → deserialize → verify equivalence with 100+ iterations
    - Add trait tags: `[Trait("Feature", "lan-screen-streaming-wpf")]` and `[Trait("Property", "Property 1: Configuration Round-Trip Preservation")]`
    - Generate test cases with: nulls, defaults, min/max port values (1024-65535), edge case bitrates, various PIN formats

- [ ] 2. Validation and settings services
  - [ ] 2.1 Implement ValidationService with IP/port/PIN validation
    - Create `ValidationService` class with methods: `ValidateIpAddress`, `ValidatePort`, `ValidatePin`, `ValidateEncodingSettings`
    - Implement IPv4 format validation, reject 0.0.0.0, multicast (>= 224.x.x.x), broadcast addresses
    - Validate port range: 1024-65535 with user-friendly error messages
    - Validate PIN: 4-8 digits, non-empty
    - Validate encoding: bitrate 500 Kbps - 50 Mbps, framerate (15/24/30/60 fps), resolution <= source monitor
    - Return `ValidationResult` with `IsValid` and `ErrorMessage` properties
    - _Requirements: 3.1-3.6, 5.2-5.4, 13.2_

  - [ ]* 2.2 Write property test for validation enforcement
    - **Property 2: Configuration Validation Enforcement**
    - **Validates: Requirements 27.5, 3.1-3.6, 5.2-5.4**
    - Generate random invalid configurations using FsCheck: ports <1024 or >65535, bitrates out of range, invalid framerates, malformed IPs
    - Verify `ValidationService.ValidatePort`, `ValidateIpAddress`, `ValidateEncodingSettings` return `IsValid = false` for all invalid inputs
    - Run 100+ iterations per validation method
    - Add trait tags: `[Trait("Feature", "lan-screen-streaming-wpf")]` and `[Trait("Property", "Property 2: Configuration Validation Enforcement")]`

  - [ ] 2.3 Implement SettingsService for configuration persistence
    - Create `SettingsService` class with `LoadSettingsAsync`, `SaveSettingsAsync`, `ResetToDefaultsAsync` methods
    - Store settings in `%LOCALAPPDATA%/LanScreenStreaming/settings.json`
    - Use `System.Text.Json` with `WriteIndented = true` and `PropertyNameCaseInsensitive = true`
    - Handle missing/corrupted files gracefully with defaults and logging
    - _Requirements: 22.1-22.5, 27.6_

  - [ ] 2.4 Add port availability and network reachability validation
    - Implement `ValidatePortAvailabilityAsync` in `ValidationService`: bind test listener to check if port is free
    - Implement `ValidateNetworkReachabilityAsync`: attempt TCP connection with 3-second timeout
    - Return descriptive errors: "Port X is already in use", "Connection to host:port timed out"
    - _Requirements: 3.5-3.6, 11.3-11.4_

- [ ] 3. Checkpoint - Ensure all tests pass
  - Ensure all tests pass, ask the user if questions arise.

- [ ] 4. Custom binary protocol and packet serialization
  - [ ] 4.1 Define packet types and data structures
    - Create `PacketType` enum: Hello, HelloAck, AuthRequest, AuthResponse, AuthSuccess, AuthFailure, StreamConfig, VideoFrame, Ping, Pong, Stats, Bye
    - Create packet payload classes: `HelloPacket`, `StreamConfigPacket`, `VideoFramePacket`, `StatsPacket` with JSON serialization attributes
    - Define `Packet` class with magic (0x4C53), version (0x01), type, sequence number, timestamp, payload length, CRC32
    - Header size: 24 bytes (magic: 2, version: 1, type: 1, sequence: 4, timestamp: 8, payload length: 4, CRC: 4)
    - _Requirements: 8.1-8.4_

  - [ ] 4.2 Implement PacketSerializer with CRC32 validation
    - Create `PacketSerializer` static class with `Serialize<T>(PacketType, T)` and `DeserializeAsync(NetworkStream, CancellationToken)` methods
    - Implement thread-safe sequence number generation with `Interlocked.Increment`
    - Serialize payload to JSON bytes, write header + payload to binary stream
    - Calculate CRC32 over header + payload, append to packet
    - Deserialize: validate magic (0x4C53), version (0x01), read header fields, read payload, validate CRC32
    - Throw `InvalidDataException` on magic/version mismatch or CRC failure
    - _Requirements: 8.5-8.7, 29.1-29.2_

  - [ ]* 4.3 Write unit tests for packet serialization
    - Test successful serialization/deserialization round-trip for each packet type
    - Test invalid magic number detection
    - Test CRC32 validation failure with corrupted data
    - Test sequence number monotonic increment
    - Test malformed packet handling (incomplete header, truncated payload)
    - _Requirements: 8.6_

- [ ] 5. Connection state machine and session management
  - [ ] 5.1 Implement ConnectionState enum and state machine logic
    - Create `ConnectionState` enum: Disconnected, Connecting, Handshaking, Authenticating, Streaming, Degraded, Closing, Error, Reconnecting
    - Document state transitions: Disconnected → Connecting → Handshaking → Authenticating → Streaming, Streaming ↔ Degraded, Error → Reconnecting
    - Add state transition logging with timestamps and reason
    - _Requirements: 23.1-23.4_

  - [ ] 5.2 Implement ClientSession class for per-client management
    - Create `ClientSession` class managing single client connection
    - Initialize with `TcpClient`, generate unique session ID (8-char GUID prefix)
    - Create bounded `Channel<VideoFramePacket>` with capacity 100, `DropOldest` mode
    - Track: session ID, remote endpoint, connection time, bytes sent, connection state
    - Implement `EnqueueFrameAsync` to write to channel, `SendPacketsAsync` background task to drain channel
    - _Requirements: 7.3, 28.1-28.3_

  - [ ] 5.3 Implement heartbeat monitoring in ClientSession
    - Start `HeartbeatMonitorAsync` background task sending ping every 5 seconds
    - Track last pong timestamp, transition to Degraded if no response in 10 seconds
    - Close connection if no response in 30 seconds with "Heartbeat timeout" reason
    - _Requirements: 9.1-9.5_

  - [ ] 5.4 Implement graceful disconnect with Bye packet
    - Add `DisconnectAsync(string reason)` method in `ClientSession`
    - Send Bye packet with reason, close NetworkStream, dispose TcpClient
    - Complete channel writer, cancel background tasks with CancellationTokenSource
    - Transition state: Closing → Disconnected
    - _Requirements: 24.3_

- [ ] 6. SessionManager for multi-client management
  - [ ] 6.1 Implement SessionManager with concurrent session tracking
    - Create `SessionManager` class with `ConcurrentDictionary<string, ClientSession>` for active sessions
    - Implement `CreateSessionAsync`: create `ClientSession`, add to dictionary, log connection
    - Implement `BroadcastToAllAsync(VideoFramePacket)`: enqueue frame to all session channels in parallel
    - Implement `DisconnectSessionAsync(sessionId, reason)`: remove from dictionary, disconnect session
    - Implement `DisconnectAllAsync`: gracefully disconnect all sessions during shutdown
    - _Requirements: 7.1-7.2, 7.5_

  - [ ] 6.2 Add client blocking and connection limiting
    - Add `HashSet<IPAddress>` for blocked IP addresses
    - Check blocked list in `CreateSessionAsync`, reject connection if IP is blocked
    - Implement connection limit (20 max), reject with error message if limit reached
    - Implement rate limiting: track connection attempts per IP (5/minute), temporarily block violators for 5 minutes
    - _Requirements: 7.6-7.7, 14.1-14.6_

  - [ ]* 6.3 Write unit tests for session management
    - Test session creation and tracking with unique session IDs
    - Test broadcast to multiple sessions in parallel
    - Test graceful disconnect removes session from dictionary
    - Test connection limit enforcement (21st connection rejected)
    - Test IP blocking and rate limiting logic
    - _Requirements: 7.5, 14.5_

- [ ] 7. Checkpoint - Ensure all tests pass
  - Ensure all tests pass, ask the user if questions arise.

- [ ] 8. StreamServer for broadcast mode
  - [ ] 8.1 Implement StreamServer TCP listener and client acceptance
    - Create `StreamServer` class with `TcpListener`, `SessionManager`, `IVideoEncoder` dependencies
    - Implement `StartAsync(IPAddress bindAddress, int port, string pin)`: bind listener, start accepting connections
    - Background task `AcceptClientsAsync`: accept TcpClient in loop, delegate to SessionManager
    - Set listener backlog to 20 concurrent pending connections
    - Track `IsRunning` state and `LocalEndPoint` properties
    - _Requirements: 6.1-6.5, 7.1_

  - [ ] 8.2 Implement session handshake and authentication flow
    - In `HandleSessionAsync`: wait for Hello packet from client, validate client version
    - Send HelloAck packet to acknowledge handshake
    - Send AuthRequest packet if PIN is configured
    - Validate received AuthResponse against configured PIN
    - Send AuthSuccess or AuthFailure packet based on validation result
    - Disconnect on authentication failure with logged reason including client IP
    - _Requirements: 13.3-13.6, 8.2_

  - [ ] 8.3 Implement StreamConfig distribution and frame broadcasting
    - After successful authentication, send `StreamConfig` packet with resolution, framerate, bitrate, codec profile
    - Add authenticated session to active broadcast list
    - Implement `BroadcastFrameAsync(VideoFramePacket)`: call `SessionManager.BroadcastToAllAsync`
    - Handle per-client queue overflow: log warning when client queue is consistently full
    - _Requirements: 28.4-28.5_

  - [ ] 8.4 Implement StopAsync with graceful shutdown
    - Cancel accept loop with CancellationTokenSource
    - Stop TcpListener
    - Call `SessionManager.DisconnectAllAsync` to close all client connections
    - Set `IsRunning = false`, log shutdown completion
    - _Requirements: 24.3_

  - [ ]* 8.5 Write integration tests for StreamServer
    - Test server bind and listen on configured IP/port
    - Test client connection acceptance and session creation
    - Test handshake flow: Hello → HelloAck
    - Test authentication: AuthRequest → AuthResponse → AuthSuccess/AuthFailure
    - Test graceful shutdown disconnects all clients
    - _Requirements: 6.6, 13.5-13.6_

- [ ] 9. StreamClient for receive mode
  - [ ] 9.1 Implement StreamClient TCP connection and handshake
    - Create `StreamClient` class with `TcpClient`, `NetworkStream`, `IVideoDecoder` dependencies
    - Implement `ConnectAsync(string host, int port, string pin)`: establish TCP connection
    - Send Hello packet with client version, hostname, max resolution capability
    - Receive and validate HelloAck packet
    - Track `ConnectionState`, `RemoteEndPoint`, `BytesReceived` properties
    - _Requirements: 11.1-11.3, 11.5_

  - [ ] 9.2 Implement client authentication and stream configuration
    - Receive AuthRequest packet, send AuthResponse with PIN
    - Receive AuthSuccess or AuthFailure response
    - Transition to Error state on AuthFailure, disconnect
    - Receive StreamConfig packet with resolution, framerate, bitrate
    - Initialize video decoder with received configuration
    - Transition to Streaming state after successful setup
    - _Requirements: 13.4-13.5_

  - [ ] 9.3 Implement packet receive loop and frame decoding
    - Background task `ReceivePacketsAsync`: continuously read packets from NetworkStream
    - Deserialize packets using `PacketSerializer.DeserializeAsync`
    - Handle VideoFrame packets: decode using `IVideoDecoder.DecodeAsync`, raise `FrameReceived` event
    - Handle Ping packets: respond with Pong packet immediately
    - Handle Bye packets: log reason, disconnect gracefully
    - Track `BytesReceived`, validate packet sequence numbers, log out-of-order warnings
    - _Requirements: 11.7-11.8, 29.3-29.4_

  - [ ] 9.4 Implement heartbeat monitoring for receiver
    - Background task `HeartbeatAsync`: track time since last ping received
    - Transition to Error state if no ping received for 30 seconds
    - Log heartbeat timeout with broadcaster IP
    - _Requirements: 9.4-9.5_

  - [ ] 9.5 Implement auto-reconnect with exponential backoff
    - On connection loss, transition to Reconnecting state
    - Implement backoff loop: start at 1 second, double after each failure, max 60 seconds
    - Display reconnection countdown in UI (status property)
    - Call `ConnectAsync` with cached host/port/PIN
    - Reset backoff to 1 second on successful reconnection
    - Allow manual stop during reconnection
    - _Requirements: 10.1-10.6_

  - [ ] 9.6 Implement DisconnectAsync for manual disconnect
    - Cancel background tasks (receive loop, heartbeat monitor)
    - Send Bye packet with "User disconnected" reason
    - Close NetworkStream and TcpClient
    - Transition to Disconnected state
    - _Requirements: 24.3_

  - [ ]* 9.7 Write integration tests for StreamClient
    - Test TCP connection establishment to mock server
    - Test handshake and authentication flows
    - Test packet receive and deserialization
    - Test heartbeat response to ping packets
    - Test auto-reconnect with exponential backoff timing
    - Test manual disconnect cancels reconnection
    - _Requirements: 11.5, 10.5_

- [ ] 10. Checkpoint - Ensure all tests pass
  - Ensure all tests pass, ask the user if questions arise.

- [ ] 11. Screen capture abstraction layer
  - [ ] 11.1 Define IScreenCapturer interface
    - Create `IScreenCapturer` interface with methods: `EnumerateMonitorsAsync`, `InitializeAsync(MonitorInfo, targetFps)`, `StartCaptureAsync`, `StopCaptureAsync`
    - Define `MonitorInfo` model: device name, width, height, refresh rate, isPrimary flag
    - Define `CapturedFrame` model: D3D11Texture pointer (IntPtr), width, height, capture timestamp (ticks)
    - Add `event Action<CapturedFrame> FrameCaptured` for captured frame notifications
    - _Requirements: 4.1-4.3_

  - [ ] 11.2 Implement WgcCapturer using Windows Graphics Capture
    - Create `WgcCapturer` class implementing `IScreenCapturer`
    - Implement `EnumerateMonitorsAsync`: query system for connected displays, return `MonitorInfo` list
    - Implement `InitializeAsync`: create Direct3D11 device, `GraphicsCaptureItem` for monitor, `Direct3D11CaptureFramePool` with 2-frame buffer
    - Register `FrameArrived` event handler: extract `ID3D11Texture2D`, wrap in `CapturedFrame`, invoke `FrameCaptured` event
    - Implement `StartCaptureAsync`: call `GraphicsCaptureSession.StartCapture()` with cursor enabled
    - Implement `StopCaptureAsync`: close session and frame pool
    - _Requirements: 4.4-4.5, 18.1_

  - [ ]* 11.3 Write unit tests for screen capture (mock-based)
    - Mock `IScreenCapturer` for testing without actual GPU hardware
    - Test `EnumerateMonitorsAsync` returns non-empty list with valid monitor properties
    - Test `FrameCaptured` event is raised after `StartCaptureAsync`
    - Test `StopCaptureAsync` prevents further frame events
    - _Requirements: 4.1_

- [ ] 12. Video encoding abstraction layer
  - [ ] 12.1 Define IVideoEncoder interface
    - Create `IVideoEncoder` interface with methods: `InitializeAsync(width, height, framerate, bitrate, useHardware)`, `EncodeAsync(CapturedFrame, CancellationToken)`, `DisposeAsync`
    - Define `EncodedFrame` model: byte[] data, isKeyframe flag, timestamp, frame number
    - Add `bool IsHardwareAccelerated` property
    - _Requirements: 5.5-5.6_

  - [ ] 12.2 Implement MediaFoundationEncoder with hardware acceleration
    - Create `MediaFoundationEncoder` class implementing `IVideoEncoder`
    - Implement `InitializeAsync`: attempt hardware encoder (NVENC, QuickSync, AMF) via MFT category search
    - If hardware fails, fallback to software encoder with logged warning
    - Configure input type: NV12 from GPU texture, output type: H.264 with configured bitrate/framerate/resolution
    - Set `IsHardwareAccelerated = true` if hardware encoder initialized successfully
    - _Requirements: 5.6-5.7, 18.2_

  - [ ] 12.3 Implement EncodeAsync with Media Foundation Transform
    - Create input sample from D3D11 texture using Media Foundation interop
    - Set sample timestamp from `CapturedFrame.CaptureTimestamp`
    - Call `IMFTransform.ProcessInput` with sample
    - Call `IMFTransform.ProcessOutput` to retrieve encoded H.264 NAL units
    - Handle `MF_E_TRANSFORM_NEED_MORE_INPUT` (encoder buffering, return null)
    - Extract byte[] data from output buffer, detect keyframe from `MFSampleExtension_CleanPoint` attribute
    - Increment frame number, return `EncodedFrame`
    - _Requirements: 18.2_

  - [ ] 12.4 Implement DisposeAsync for encoder cleanup
    - Send `MFT_MESSAGE_COMMAND_DRAIN` to flush encoder pipeline
    - Dispose `IMFTransform` and Media Foundation resources
    - Call `MediaFoundation.Shutdown()`
    - _Requirements: 24.3_

  - [ ]* 12.5 Write unit tests for video encoder (mock-based)
    - Mock `IVideoEncoder` to test without actual GPU encoding
    - Test hardware acceleration detection (check `IsHardwareAccelerated` property)
    - Test `EncodeAsync` returns `EncodedFrame` with non-empty data
    - Test keyframe detection (first frame should be keyframe)
    - Test frame number increments monotonically
    - _Requirements: 5.7_

- [ ] 13. Video decoding abstraction layer
  - [ ] 13.1 Define IVideoDecoder interface
    - Create `IVideoDecoder` interface with methods: `InitializeAsync(width, height, framerate)`, `DecodeAsync(byte[] encodedData, CancellationToken)`, `DisposeAsync`
    - Define `DecodedFrame` model: WriteableBitmap (for WPF rendering), width, height, decode timestamp
    - Add `bool IsHardwareAccelerated` property
    - _Requirements: 11.6-11.7_

  - [ ] 13.2 Implement MediaFoundationDecoder with hardware acceleration
    - Create `MediaFoundationDecoder` class implementing `IVideoDecoder`
    - Implement `InitializeAsync`: attempt hardware decoder (D3D11-aware H.264 decoder)
    - If hardware fails, fallback to software decoder with logged warning
    - Configure input type: H.264, output type: RGB32 or NV12 for conversion to WPF bitmap
    - Set `IsHardwareAccelerated = true` if hardware decoder initialized
    - _Requirements: 11.6, 18.3_

  - [ ] 13.3 Implement DecodeAsync with WriteableBitmap conversion
    - Create input sample from byte[] H.264 data
    - Call `IMFTransform.ProcessInput` with sample
    - Call `IMFTransform.ProcessOutput` to retrieve decoded frame buffer
    - Extract RGB32 pixel data from output buffer
    - Create `WriteableBitmap` with decoded dimensions, copy pixel data to `BackBuffer`
    - Lock/unlock bitmap, mark dirty rect, set decode timestamp
    - Return `DecodedFrame` with bitmap ready for WPF rendering
    - _Requirements: 11.7-11.8_

  - [ ] 13.4 Implement DisposeAsync for decoder cleanup
    - Send `MFT_MESSAGE_COMMAND_DRAIN` to flush decoder pipeline
    - Dispose `IMFTransform` and Media Foundation resources
    - Call `MediaFoundation.Shutdown()`
    - _Requirements: 24.3_

  - [ ]* 13.5 Write unit tests for video decoder (mock-based)
    - Mock `IVideoDecoder` to test without actual GPU decoding
    - Test `DecodeAsync` returns `DecodedFrame` with valid WriteableBitmap
    - Test bitmap dimensions match configured resolution
    - Test hardware acceleration detection
    - _Requirements: 11.6_

- [ ] 14. Checkpoint - Ensure all tests pass
  - Ensure all tests pass, ask the user if questions arise.

- [ ] 15. MVVM ViewModels: BroadcastViewModel
  - [ ] 15.1 Implement BroadcastViewModel with CommunityToolkit.Mvvm
    - Create `BroadcastViewModel` class inheriting `ObservableObject`
    - Inject dependencies: `StreamServer`, `IScreenCapturer`, `IVideoEncoder`, `ValidationService`, `SettingsService`, `ILogger`
    - Add observable properties: `NetworkInterfaces`, `SelectedNetworkInterface`, `Monitors`, `SelectedMonitor`, `Port`, `Pin`, `Bitrate`, `Framerate`, `IsBroadcasting`, `ServerEndpoint`, `ConnectedClients`
    - Implement `InitializeAsync`: load network interfaces, monitors, and saved settings
    - _Requirements: 2.1-2.5, 4.1-4.3, 26.1-26.4_

  - [ ] 15.2 Implement StartBroadcast command with validation
    - Create `StartBroadcastCommand` using `[RelayCommand]` attribute with `CanExecute = CanStartBroadcast`
    - Validate IP address, port, PIN, encoding settings using `ValidationService`
    - Display user-friendly error messages in UI (via message box or status property) if validation fails
    - Check port availability asynchronously before binding
    - Initialize screen capturer with selected monitor and target framerate
    - Initialize video encoder with configured bitrate, framerate, resolution, hardware acceleration
    - Start StreamServer with selected IP, port, PIN
    - Set `IsBroadcasting = true`, update `ServerEndpoint` display
    - _Requirements: 3.1-3.6, 5.1-5.7, 6.1-6.6_

  - [ ] 15.3 Wire screen capture to video encoding and broadcasting
    - Subscribe to `IScreenCapturer.FrameCaptured` event in `StartBroadcastCommand`
    - On each captured frame: call `IVideoEncoder.EncodeAsync` to get `EncodedFrame`
    - Create `VideoFramePacket` from `EncodedFrame` with timestamp, keyframe flag, frame number, encoded data
    - Call `StreamServer.BroadcastFrameAsync(VideoFramePacket)` to send to all clients
    - Log encoding errors and dropped frames
    - _Requirements: 4.5, 5.5, 6.6_

  - [ ] 15.4 Implement StopBroadcast command and cleanup
    - Create `StopBroadcastCommand` using `[RelayCommand]`
    - Stop screen capturer: `IScreenCapturer.StopCaptureAsync()`
    - Dispose video encoder: `IVideoEncoder.DisposeAsync()`
    - Stop StreamServer: `StreamServer.StopAsync()` to disconnect all clients
    - Set `IsBroadcasting = false`, clear `ConnectedClients` collection
    - _Requirements: 24.3_

  - [ ] 15.5 Implement connected clients observable collection and actions
    - Sync `ConnectedClients` observable collection with `SessionManager.ActiveSessions`
    - Display client IP, connection time, connection state, bytes sent for each client
    - Implement `KickClientCommand(sessionId)`: call `SessionManager.DisconnectSessionAsync` with reason
    - Implement `BlockClientCommand(ipAddress)`: add to blocked list, kick client, persist to settings
    - _Requirements: 7.2-7.7_

  - [ ]* 15.6 Write unit tests for BroadcastViewModel
    - Mock all service dependencies
    - Test `InitializeAsync` loads network interfaces and monitors
    - Test `StartBroadcastCommand` validates settings before starting
    - Test `StartBroadcastCommand` disabled when already broadcasting
    - Test `StopBroadcastCommand` cleans up resources
    - Test kick and block client commands remove from active list
    - _Requirements: 26.3-26.4_

- [ ] 16. MVVM ViewModels: ReceiveViewModel
  - [ ] 16.1 Implement ReceiveViewModel with CommunityToolkit.Mvvm
    - Create `ReceiveViewModel` class inheriting `ObservableObject`
    - Inject dependencies: `StreamClient`, `IVideoDecoder`, `ValidationService`, `SettingsService`, `ILogger`
    - Add observable properties: `BroadcasterIp`, `Port`, `Pin`, `IsConnected`, `ConnectionState`, `CurrentFrame` (WriteableBitmap), `Latency`, `Framerate`, `IsFullscreen`
    - Implement `InitializeAsync`: load saved broadcaster IP/port from settings
    - _Requirements: 11.1-11.2, 26.1-26.4_

  - [ ] 16.2 Implement Connect command with validation and reachability check
    - Create `ConnectCommand` using `[RelayCommand]` with `CanExecute = CanConnect`
    - Validate broadcaster IP and port using `ValidationService`
    - Check network reachability with `ValidateNetworkReachabilityAsync` (3-second timeout)
    - Display error message if unreachable without waiting for TCP timeout
    - Call `StreamClient.ConnectAsync(ip, port, pin)` to establish connection
    - Set `IsConnected = true`, update `ConnectionState` property
    - _Requirements: 11.2-11.5_

  - [ ] 16.3 Wire decoded frames to UI display
    - Subscribe to `StreamClient.FrameReceived` event in `ConnectCommand`
    - On each decoded frame: update `CurrentFrame` property with `DecodedFrame.Bitmap`
    - WPF data binding will automatically render bitmap in Image control
    - Calculate and update `Latency` property: current time - `VideoFramePacket.CaptureTimestamp`
    - Calculate and update `Framerate` property: count frames per second
    - Log performance warnings if latency > 200ms or framerate < 28 fps
    - _Requirements: 11.7-11.8, 16.1-16.4, 17.3_

  - [ ] 16.4 Implement Disconnect command
    - Create `DisconnectCommand` using `[RelayCommand]`
    - Call `StreamClient.DisconnectAsync()` to close connection
    - Set `IsConnected = false`, clear `CurrentFrame` bitmap, reset statistics
    - _Requirements: 24.3_

  - [ ] 16.5 Implement fullscreen mode toggle
    - Create `ToggleFullscreenCommand` using `[RelayCommand]`
    - Set `IsFullscreen` property (bound to Window.WindowStyle and WindowState in XAML)
    - Show minimal overlay with connection status and exit button when fullscreen
    - Handle Escape key to exit fullscreen
    - Preserve aspect ratio in fullscreen mode
    - _Requirements: 12.1-12.5_

  - [ ] 16.6 Implement auto-reconnect UI feedback
    - Bind `ConnectionState` property to UI status indicator with color coding (green=Connected, yellow=Reconnecting, red=Error)
    - Display reconnection countdown from `StreamClient` backoff timer
    - Allow manual stop during reconnection via `DisconnectCommand`
    - _Requirements: 10.6, 23.2-23.3_

  - [ ]* 16.7 Write unit tests for ReceiveViewModel
    - Mock `StreamClient` and `IVideoDecoder` dependencies
    - Test `ConnectCommand` validates IP/port before connecting
    - Test `ConnectCommand` checks network reachability
    - Test `FrameReceived` updates `CurrentFrame` bitmap
    - Test latency and framerate calculation
    - Test `DisconnectCommand` clears connection state
    - Test fullscreen toggle changes `IsFullscreen` property
    - _Requirements: 26.3-26.4_

- [ ] 17. MVVM ViewModels: LogViewModel and SettingsViewModel
  - [ ] 17.1 Implement LogViewModel with in-memory sink integration
    - Create `LogViewModel` class inheriting `ObservableObject`
    - Inject `InMemoryLogSink` dependency to access circular buffer
    - Add observable properties: `LogEntries` (ObservableCollection), `SelectedLogLevel`, `SearchText`, `AutoScroll`
    - Implement filtering: filter `LogEntries` by selected log levels (checkboxes for Debug, Info, Warning, Error, Fatal)
    - Implement search: filter `LogEntries` by text search (case-insensitive contains)
    - Implement auto-scroll: automatically scroll to latest entry when new log added
    - _Requirements: 20.1-20.7_

  - [ ] 17.2 Implement log export and clear commands
    - Create `ExportLogsCommand`: write visible filtered logs to text file (user selects path via SaveFileDialog)
    - Create `ClearLogsCommand`: clear in-memory log buffer
    - _Requirements: 20.6_

  - [ ] 17.3 Implement SettingsViewModel for configuration management
    - Create `SettingsViewModel` class inheriting `ObservableObject`
    - Inject `SettingsService` dependency
    - Bind properties to `AppSettings` model: last mode, port, encoding settings, PIN, window position, log level
    - Implement `SaveSettingsCommand`: call `SettingsService.SaveSettingsAsync`
    - Implement `ResetToDefaultsCommand`: call `SettingsService.ResetToDefaultsAsync`, reload UI
    - _Requirements: 22.1-22.5_

  - [ ]* 17.4 Write unit tests for LogViewModel and SettingsViewModel
    - Test log filtering by level
    - Test text search filtering
    - Test auto-scroll behavior
    - Test export logs writes to file
    - Test settings save and reset to defaults
    - _Requirements: 20.5, 22.4_

- [ ] 18. Checkpoint - Ensure all tests pass
  - Ensure all tests pass, ask the user if questions arise.

- [ ] 19. WPF Views and UI: Dark theme and styles
  - [ ] 19.1 Create dark theme resource dictionary
    - Create `Themes/DarkTheme.xaml` ResourceDictionary
    - Define color palette: PrimaryBackground (#1E1E1E), SecondaryBackground (#2D2D30), TertiaryBackground (#3E3E42), PrimaryForeground (#F1F1F1), Accent (#007ACC), Success (#4EC9B0), Warning (#FFD700), Error (#F14C4C), Border (#404040)
    - Create SolidColorBrush resources for each color
    - _Requirements: 21.1-21.3_

  - [ ] 19.2 Define base control styles with vMix-inspired design
    - Style Button: accent background, white foreground, rounded corners (3px), padding (12,6), hover effect (lighter accent), disabled opacity (0.5)
    - Style TextBox: tertiary background, primary foreground, border (1px), padding (8,6)
    - Style ComboBox: tertiary background, primary foreground, padding (8,6)
    - Style DataGrid: dark row backgrounds, accent headers, border highlighting
    - Style PasswordBox: tertiary background, primary foreground, padding (8,6)
    - _Requirements: 21.4-21.5_

  - [ ] 19.3 Create connection status indicator style
    - Create `ConnectionStatusStyle` for Border element: circular (12x12), margin (0,0,8,0)
    - Data trigger bindings: ConnectionState = Connected → green background, Reconnecting → yellow, Error → red, Disconnected → gray
    - _Requirements: 23.2-23.3_

  - [ ] 19.4 Apply theme to App.xaml
    - Merge `DarkTheme.xaml` into `App.xaml` resource dictionaries
    - Set Window default background to PrimaryBackgroundBrush
    - Set default font family to Segoe UI with size 14
    - _Requirements: 21.6_

- [ ] 20. WPF Views: BroadcastView
  - [ ] 20.1 Create BroadcastView layout with configuration panel
    - Create `BroadcastView.xaml` UserControl
    - Add Grid layout: left panel (configuration), right panel (client list and status)
    - Configuration panel controls:
      - ComboBox for network interface selection (bind to `NetworkInterfaces`, `SelectedNetworkInterface`)
      - ComboBox for monitor selection (bind to `Monitors`, `SelectedMonitor`)
      - TextBox for port (bind to `Port`, two-way)
      - CheckBox for "Require PIN" (bind to `RequirePin`)
      - PasswordBox for PIN (bind to `Pin`, visible only if `RequirePin` is true)
    - _Requirements: 2.2-2.5, 4.2_

  - [ ] 20.2 Add encoding settings panel with sliders and dropdowns
    - Add Slider for bitrate (500 Kbps - 50 Mbps, bind to `Bitrate`)
    - Add ComboBox for framerate (15, 24, 30, 60 fps, bind to `Framerate`)
    - Add ComboBox for resolution presets (bind to `Width` and `Height`, filtered by selected monitor max resolution)
    - Display current encoding values with labels (e.g., "5 Mbps", "30 fps", "1920x1080")
    - _Requirements: 5.1-5.4_

  - [ ] 20.3 Add control panel with Start/Stop Broadcast buttons
    - Add Button "Start Broadcast" (bind command to `StartBroadcastCommand`, enabled when not broadcasting)
    - Add Button "Stop Broadcast" (bind command to `StopBroadcastCommand`, enabled when broadcasting)
    - Add TextBlock for server endpoint display (bind to `ServerEndpoint`, visible when broadcasting)
    - Add statistics display: client count, uptime, current bitrate (bind to `ConnectedClients.Count`, etc.)
    - _Requirements: 6.1, 6.5_

  - [ ] 20.4 Add connected clients DataGrid with actions
    - Add DataGrid with columns: IP Address, Connected Time, Status (connection state), Bytes Sent, Actions
    - Bind DataGrid ItemsSource to `ConnectedClients`
    - Add "Kick" button per row (bind to `KickClientCommand` with session ID parameter)
    - Add "Block" button per row (bind to `BlockClientCommand` with IP address parameter)
    - Use connection status indicator style for Status column
    - _Requirements: 7.2-7.7_

- [ ] 21. WPF Views: ReceiveView
  - [ ] 21.1 Create ReceiveView layout with connection panel
    - Create `ReceiveView.xaml` UserControl
    - Add Grid layout: top panel (connection controls), center (video display), bottom (status bar)
    - Connection panel controls:
      - TextBox for broadcaster IP (bind to `BroadcasterIp`, two-way)
      - TextBox for port (bind to `Port`, two-way)
      - PasswordBox for PIN (bind to `Pin`)
      - Button "Connect" (bind to `ConnectCommand`, enabled when not connected)
      - Button "Disconnect" (bind to `DisconnectCommand`, enabled when connected)
    - _Requirements: 11.1-11.2_

  - [ ] 21.2 Add video display area with aspect ratio preservation
    - Add Image control for video display (bind Image.Source to `CurrentFrame`)
    - Set Stretch mode to Uniform to preserve aspect ratio
    - Use dark background (black or primary background) when no video
    - Display placeholder text "Not Connected" when `CurrentFrame` is null
    - _Requirements: 11.8, 12.5_

  - [ ] 21.3 Add status bar with connection state and statistics
    - Add StatusBar at bottom with items:
      - Connection state indicator (Border with connection status style, bind to `ConnectionState`)
      - Connection state text (bind to `ConnectionState`, e.g., "Connected", "Reconnecting...")
      - Latency display (bind to `Latency`, format as "Latency: 45 ms")
      - Framerate display (bind to `Framerate`, format as "FPS: 30")
    - Color code latency: green if <150ms, yellow if 150-200ms, red if >200ms
    - _Requirements: 16.3, 17.3, 23.2_

  - [ ] 21.4 Implement fullscreen overlay with exit button
    - Create overlay Grid (visible only when `IsFullscreen` is true)
    - Add semi-transparent background for overlay controls
    - Add connection status and statistics display (minimal design)
    - Add "Exit Fullscreen" button (bind to `ToggleFullscreenCommand`)
    - Add Escape key handler to exit fullscreen
    - _Requirements: 12.3-12.4_

  - [ ] 21.5 Add reconnection status display
    - Display reconnection countdown when `ConnectionState` is Reconnecting (e.g., "Reconnecting in 5 seconds...")
    - Add "Stop Reconnect" button to manually cancel auto-reconnect
    - _Requirements: 10.6_

- [ ] 22. WPF Views: LogView and MainWindow
  - [ ] 22.1 Create LogView with filtering and search
    - Create `LogView.xaml` UserControl (collapsible panel, docked at bottom or right)
    - Add CheckBox filters for log levels: Debug, Information, Warning, Error, Fatal (bind to `SelectedLogLevel`)
    - Add TextBox for text search (bind to `SearchText`, two-way with update on text changed)
    - Add ListView with virtualization for log entries (bind to `LogEntries`)
    - Display columns: Timestamp, Level, Component (logger name), Message
    - Color code log levels: Debug (gray), Info (white), Warning (yellow), Error (red), Fatal (dark red)
    - _Requirements: 20.1-20.5_

  - [ ] 22.2 Add log control buttons
    - Add Button "Export Logs" (bind to `ExportLogsCommand`)
    - Add Button "Clear Logs" (bind to `ClearLogsCommand`)
    - Add CheckBox "Auto Scroll" (bind to `AutoScroll`, default true)
    - Implement auto-scroll behavior: scroll ListView to bottom when new entry added and `AutoScroll` is true
    - _Requirements: 20.6-20.7_

  - [ ] 22.3 Create MainWindow with mode switcher
    - Create `MainWindow.xaml` with header panel for mode selection
    - Add RadioButton group for "Broadcast" and "Receive" modes (bind to `CurrentMode`)
    - Add ContentControl for main view area (bind to `CurrentView`, switch between BroadcastView and ReceiveView based on mode)
    - Add LogView as collapsible panel (Expander or docked panel)
    - Load saved window position and size from settings on startup
    - Save window position and size to settings on close
    - _Requirements: 1.1-1.5, 22.2_

  - [ ] 22.4 Create MainViewModel for mode switching
    - Create `MainViewModel` class inheriting `ObservableObject`
    - Add observable properties: `CurrentMode`, `CurrentView` (object for ContentControl)
    - Inject `BroadcastViewModel` and `ReceiveViewModel` dependencies
    - Implement mode switching: when `CurrentMode` changes, update `CurrentView` to corresponding ViewModel
    - Stop any active connections before switching modes (call Disconnect/StopBroadcast)
    - Persist `CurrentMode` to settings on change
    - _Requirements: 1.2-1.5_

- [ ] 23. Checkpoint - Ensure all tests pass
  - Ensure all tests pass, ask the user if questions arise.

- [ ] 24. Windows Firewall integration and error handling
  - [ ] 24.1 Implement Windows Firewall rule check and creation
    - Check for existing firewall rule on first broadcast start (query firewall rules via `NetFwMgr` COM API or PowerShell)
    - If no rule exists, prompt user with dialog: "Add Windows Firewall exception for LAN Screen Streaming on port X?"
    - If user grants permission, create inbound rule for application executable on configured port
    - Log firewall rule creation success/failure
    - If firewall blocks port, display warning with instructions to manually configure firewall
    - _Requirements: 15.1-15.5_

  - [ ] 24.2 Implement global exception handling and error reporting
    - Add global exception handlers in `App.xaml.cs`: `DispatcherUnhandledException`, `TaskScheduler.UnobservedTaskException`
    - Log all unhandled exceptions with full stack trace using Serilog Fatal level
    - Display user-friendly error dialog with message (avoid technical jargon)
    - Offer "Export Error Report" button to save logs and exception details to file
    - For fatal errors, offer "Restart" or "Exit" options
    - For non-fatal errors, allow continued operation
    - _Requirements: 24.1-24.6_

  - [ ] 24.3 Implement graceful shutdown and resource cleanup
    - Override `OnExit` in `App.xaml.cs` to ensure clean shutdown
    - Save current settings with `SettingsService.SaveSettingsAsync`
    - Stop broadcast server and disconnect all clients if broadcasting
    - Disconnect from broadcaster if receiving
    - Dispose video encoder, decoder, screen capturer
    - Flush and close Serilog sinks
    - _Requirements: 24.3, 30.1_

- [ ] 25. Performance monitoring and logging
  - [ ] 25.1 Implement performance statistics tracking
    - Add statistics tracking in `ClientSession`: frames sent, bytes sent, average bitrate (bytes/second)
    - Add statistics tracking in `StreamClient`: frames received, dropped frames, average latency, current bitrate
    - Calculate dropped frames: detect sequence number gaps in received packets
    - Calculate average latency: moving average of (receive timestamp - capture timestamp)
    - _Requirements: 16.1-16.3, 17.1-17.5_

  - [ ] 25.2 Add performance logging and warnings
    - Log performance warnings when latency > 200ms (Requirements 16.4)
    - Log performance warnings when dropped frame rate > 5% (Requirements 17.4)
    - Log performance warnings when CPU usage > 15% (if measurable via PerformanceCounter)
    - Log statistics every 30 seconds at Information level: current framerate, latency, bitrate, dropped frames, connected clients
    - _Requirements: 30.4_

  - [ ] 25.3 Implement comprehensive application event logging
    - Log application startup with version, mode, configuration (Requirements 30.1)
    - Log client connect/disconnect events with IP and timestamp (Requirements 30.2)
    - Log encoding/decoding errors with context (Requirements 30.3)
    - Log network errors with socket state and error code (Requirements 30.5)
    - Log connection state transitions (Requirements 30.6)
    - Never log sensitive information (PIN values) in logs (Requirements 19.6)
    - _Requirements: 30.1-30.6_

  - [ ]* 25.4 Write performance tests for latency and framerate
    - Create performance test simulating 1080p 30fps streaming
    - Measure glass-to-glass latency: capture → encode → transmit → receive → decode → display
    - Assert latency ≤ 150ms under normal conditions (local network, no load)
    - Measure sustained framerate over 60 seconds, assert <1% dropped frames
    - Measure CPU usage during streaming, assert <15% on modern quad-core
    - _Requirements: 16.1, 17.1-17.2, 18.5_

- [ ] 26. Final integration and end-to-end testing
  - [ ] 26.1 Wire all ViewModels and Views with dependency injection
    - Register all ViewModels in DI container: `MainViewModel`, `BroadcastViewModel`, `ReceiveViewModel`, `LogViewModel`, `SettingsViewModel`
    - Set View DataContexts to corresponding ViewModels via DI
    - Verify all commands and data bindings work correctly
    - _Requirements: 26.6_

  - [ ] 26.2 Test complete broadcast workflow end-to-end
    - Start application in Broadcast mode
    - Select network interface, monitor, configure encoding settings
    - Start broadcast, verify server listens on configured port
    - Simulate client connection, verify handshake and authentication
    - Verify video frames are captured, encoded, and broadcasted
    - Monitor performance statistics, verify latency and framerate targets
    - Stop broadcast, verify graceful shutdown and resource cleanup
    - _Requirements: 1.1-1.5, 6.1-6.6, 7.1-7.7_

  - [ ] 26.3 Test complete receive workflow end-to-end
    - Start application in Receive mode
    - Enter broadcaster IP/port, connect
    - Verify network reachability check before connection attempt
    - Verify handshake and authentication
    - Verify video frames are received, decoded, and displayed
    - Monitor latency and framerate statistics in UI
    - Test fullscreen mode toggle
    - Disconnect, verify graceful cleanup
    - _Requirements: 11.1-11.8, 12.1-12.5_

  - [ ] 26.4 Test auto-reconnect and error recovery
    - Establish connection, simulate network interruption (disconnect broadcaster)
    - Verify receiver transitions to Reconnecting state
    - Verify exponential backoff timing (1s, 2s, 4s, 8s, ...)
    - Restart broadcaster, verify successful reconnection
    - Verify video streaming resumes without issues
    - Test manual stop during reconnection
    - _Requirements: 10.1-10.6_

  - [ ] 26.5 Test multi-client scenarios
    - Start broadcaster, connect 3+ receivers simultaneously
    - Verify all receivers display video correctly
    - Verify per-client queue management (simulate slow receiver)
    - Verify slow receiver drops old frames without impacting others
    - Kick one client from broadcaster, verify only that client disconnects
    - Block one client IP, verify reconnection attempts are rejected
    - _Requirements: 7.1-7.7, 28.1-28.6_

  - [ ]* 26.6 Write integration tests for end-to-end scenarios
    - Mock network layer for automated testing
    - Test full handshake and authentication flow
    - Test video frame transmission: encode → serialize → deserialize → decode
    - Test multi-client broadcast with parallel packet delivery
    - Test heartbeat timeout detection
    - Test auto-reconnect logic with mocked delays
    - Test settings persistence: save → exit → restart → verify loaded settings
    - _Requirements: 8.7, 22.5_

- [ ] 27. Final checkpoint and documentation
  - [ ] 27.1 Run all unit and integration tests
    - Execute all xUnit tests in solution
    - Verify all property-based tests pass (100+ iterations each)
    - Fix any failing tests
    - Verify test coverage for critical paths: networking, encoding/decoding, validation

  - [ ] 27.2 Verify all requirements are met
    - Cross-reference tasks with requirements document
    - Verify each requirement has corresponding implementation and tests
    - Document any deviations or unimplemented features

  - [ ] 27.3 Final performance validation
    - Run application on target hardware
    - Verify glass-to-glass latency ≤150ms at 1080p 30fps
    - Verify sustained 30fps with <1% dropped frames
    - Verify CPU usage <15% with hardware acceleration
    - Verify stable memory usage over extended runtime (24 hours if possible)
    - _Requirements: 16.1, 17.1-17.2, 17.5, 18.5_

  - [ ] 27.4 Create user documentation
    - Document system requirements: Windows 10/11, .NET 8 runtime, GPU with H.264 hardware encode/decode support
    - Document setup instructions: install, configure firewall, first run
    - Document broadcast mode: network interface selection, monitor selection, encoding settings, client management
    - Document receive mode: connection setup, fullscreen mode, performance statistics
    - Document troubleshooting: common errors, firewall issues, performance problems

  - [ ] 27.5 Package application for distribution
    - Create installer or publish as self-contained deployment
    - Include .NET 8 runtime if using self-contained
    - Sign executable if code signing certificate available
    - Test installer on clean Windows installation

## Notes

- **Programming Language**: C# with .NET 8 and WPF (specified in design document)
- **Property-Based Testing**: Only two properties (configuration round-trip and validation enforcement) using FsCheck with 100+ iterations minimum
- **Tasks marked with `*` are optional** and can be skipped for faster MVP delivery
- **Hardware Dependencies**: Screen capture, encoding, and decoding require GPU with H.264 support (NVENC, QuickSync, or AMF)
- **Testing Strategy**: Mock-based unit tests for services, integration tests for networking, manual testing for UI/UX and real-world performance
- **Checkpoints**: Multiple checkpoints ensure incremental validation and user feedback opportunities
- Each task references specific requirements for traceability to the requirements document
- **Performance Targets**: Glass-to-glass latency ≤150ms, sustained 30fps, CPU <15%, stable memory over 24 hours
- **Security**: PIN authentication, rate limiting (5 attempts/minute), connection limit (20 clients), packet validation with CRC32

## Task Dependency Graph

```json
{
  "waves": [
    {
      "id": 0,
      "tasks": ["1.1", "1.2", "1.3"]
    },
    {
      "id": 1,
      "tasks": ["1.4", "2.1", "2.3"]
    },
    {
      "id": 2,
      "tasks": ["2.2", "2.4", "4.1"]
    },
    {
      "id": 3,
      "tasks": ["4.2", "5.1", "11.1"]
    },
    {
      "id": 4,
      "tasks": ["4.3", "5.2", "11.2"]
    },
    {
      "id": 5,
      "tasks": ["5.3", "5.4", "6.1", "11.3", "12.1"]
    },
    {
      "id": 6,
      "tasks": ["6.2", "12.2", "13.1"]
    },
    {
      "id": 7,
      "tasks": ["6.3", "8.1", "12.3", "13.2"]
    },
    {
      "id": 8,
      "tasks": ["8.2", "12.4", "13.3"]
    },
    {
      "id": 9,
      "tasks": ["8.3", "12.5", "13.4"]
    },
    {
      "id": 10,
      "tasks": ["8.4", "13.5", "9.1"]
    },
    {
      "id": 11,
      "tasks": ["8.5", "9.2"]
    },
    {
      "id": 12,
      "tasks": ["9.3", "9.4"]
    },
    {
      "id": 13,
      "tasks": ["9.5", "9.6"]
    },
    {
      "id": 14,
      "tasks": ["9.7", "15.1", "16.1", "17.1"]
    },
    {
      "id": 15,
      "tasks": ["15.2", "16.2", "17.2"]
    },
    {
      "id": 16,
      "tasks": ["15.3", "16.3", "17.3"]
    },
    {
      "id": 17,
      "tasks": ["15.4", "16.4", "17.4"]
    },
    {
      "id": 18,
      "tasks": ["15.5", "16.5", "19.1"]
    },
    {
      "id": 19,
      "tasks": ["15.6", "16.6", "19.2"]
    },
    {
      "id": 20,
      "tasks": ["16.7", "19.3", "19.4"]
    },
    {
      "id": 21,
      "tasks": ["20.1", "20.2", "21.1"]
    },
    {
      "id": 22,
      "tasks": ["20.3", "21.2", "22.1"]
    },
    {
      "id": 23,
      "tasks": ["20.4", "21.3", "22.2"]
    },
    {
      "id": 24,
      "tasks": ["21.4", "22.3"]
    },
    {
      "id": 25,
      "tasks": ["21.5", "22.4", "24.1"]
    },
    {
      "id": 26,
      "tasks": ["24.2", "24.3", "25.1"]
    },
    {
      "id": 27,
      "tasks": ["25.2", "25.3"]
    },
    {
      "id": 28,
      "tasks": ["25.4", "26.1"]
    },
    {
      "id": 29,
      "tasks": ["26.2", "26.3"]
    },
    {
      "id": 30,
      "tasks": ["26.4", "26.5"]
    },
    {
      "id": 31,
      "tasks": ["26.6", "27.1"]
    },
    {
      "id": 32,
      "tasks": ["27.2", "27.3"]
    },
    {
      "id": 33,
      "tasks": ["27.4", "27.5"]
    }
  ]
}
```
