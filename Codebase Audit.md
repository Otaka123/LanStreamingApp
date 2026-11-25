# Codebase Audit

Deliverable for **Step 1 — Codebase Audit** of
`LAN_Screen_Sharing_Engineering_Implementation_Prompt.md`.

This document records the **actual** implementation discovered by reading the
repository. Nothing here is assumed from class names; every statement is traced to
source. Anything that could not be determined from the code is explicitly marked
**UNKNOWN**.

The network transport was **not** modified during this audit (per Section 6).

---

## 1. Project and dependency map

### 1.1 Solution

`LanScreenStreaming.slnx` (new XML solution format) contains three projects:

| Project | Path | Target | Type |
| --- | --- | --- | --- |
| `LanScreenStreaming.App` | `LanScreenStreaming.App/LanScreenStreaming.App.csproj` | `net10.0-windows` | WinExe, WPF |
| `LanScreenStreaming.Core` | `LanScreenStreaming.Core/LanScreenStreaming.Core.csproj` | `net10.0` | Class library |
| `LanScreenStreaming.Tests` | `lanscreenstreaming.tests/LanScreenStreaming.Tests.csproj` | `net10.0` | xUnit test project |

> Note: the solution file references `LanScreenStreaming.Tests/…` while the folder
> on disk is `lanscreenstreaming.tests/`. Windows is case-insensitive so builds
> succeed, but this is a latent portability issue.

Reference direction: `App → Core`, `Tests → Core`.

Stale `net8.0` / `net8.0-windows` build outputs still exist under `bin/` and
`obj/`; the current `TargetFramework` values are `net10.0` / `net10.0-windows`.

### 1.2 App dependencies (`LanScreenStreaming.App.csproj`)

- `CommunityToolkit.Mvvm` 8.4.2 — MVVM source generators (`[ObservableProperty]`, `[RelayCommand]`).
- `Microsoft.Extensions.DependencyInjection` / `Hosting` / `Logging` 11.0.0.
- `Serilog` 4.4.0, `Serilog.Extensions.Logging` 10.0.0, `Serilog.Sinks.File` 7.0.0.

### 1.3 Core dependencies (`LanScreenStreaming.Core.csproj`)

- `Microsoft.Extensions.Logging.Abstractions` 8.0.0
- `Serilog` 4.1.0 / `Serilog.Sinks.File` 6.0.0
- `System.Text.Json` 11.0.0
- `System.Drawing.Common` 8.0.0 (used for capture + BGRA pixel access)
- `TerraFX.Interop.Windows` 10.0.26100.6
- `Vortice.Direct3D11` 3.8.3, `Vortice.MediaFoundation` 3.8.3 (Media Foundation interop)
- `FFMediaToolkit` 4.5.1 (plus transitive `FFmpeg.AutoGen`)

> `FFMediaToolkit` / `FFmpeg.AutoGen` appear **unused** by any source file in the
> audit. They still ship FFmpeg native binaries into the published output
> (visible in `bin/Release/…`: `FFMediaToolkit.dll`, `FFmpeg.AutoGen.dll`).
> Candidate dead dependency (see §7).

### 1.4 Windows requirements

- WPF (`UseWPF=true`) ⇒ Windows-only UI.
- `System.Drawing` / GDI / P/Invoke (`StretchBlt`, `EnumDisplayMonitors`, `D3D11CreateDevice`) ⇒ Windows-only.
- Compiler flags `CA1416` (≈40 warnings) confirm the drawing/D3D call sites are Windows-only.

### 1.5 Namespaces / folders (Core)

```
Core/
  Capture/    IScreenCapturer, WgcCapturer, MonitorInfo, CapturedFrame
  Encoding/   IVideoEncoder, EncodedFrame, MediaFoundationEncoder, YuvConverter
  Decoding/   IVideoDecoder, DecodedFrame, MediaFoundationDecoder
  Protocol/   Packet, PacketType, PacketSerializer, ConnectionState(+StateMachine),
              Crc32, HelloPacket, AuthPackets, StreamConfigPacket, VideoFramePacket,
              StatsPacket, HeartbeatPackets, ByePacket
  Server/     StreamServer
  Client/     StreamClient
  Session/    SessionManager, ClientSession
  Services/   SettingsService, ValidationService
  Logging/    LoggingService, InMemoryLogSink
  Models/     AppSettings, BroadcastSettings, ReceiveSettings, EncodingSettings,
              WindowSettings, LogSettings, ApplicationMode, LogLevel
  Class1.cs   (placeholder)
```

---

## 2. Current architecture overview

A single WPF host runs either **Broadcast** (presenter mode) or **Receive**
(viewer mode), switched by `MainViewModel` (both `BroadcastViewModel` and
`ReceiveViewModel` are resolved as singletons, and only one is shown at a time).

- **Capture** is GDI `StretchBlt` from the desktop DC (not Windows Graphics Capture,
  despite the class name `WgcCapturer`).
- **Encode / decode** is Media Foundation H.264 (software MFT).
- **Transport** is a single **TCP** connection per viewer carrying *both* control
  messages (JSON payloads) and encoded video frames (binary payloads) on the same
  stream, framed by a 24-byte header + CRC32.
- **No discovery**: the viewer enters the presenter IP manually.

### 2.1 Dependency injection and service registration

`App.OnStartup` (`App.xaml.cs` L29–166):

1. Configures Serilog: file sink at
   `%LOCALAPPDATA%\LanScreenStreaming\logs\app-.log` (daily roll, 7 retained) plus
   an in-memory sink (`InMemoryLogSink`) used by the Log view.
2. Builds a generic host DI container (all singletons):

| Registration | Type |
| --- | --- |
| `InMemoryLogSink` | instance |
| `LoggingService` | singleton |
| `ValidationService` | singleton |
| `SettingsService` | singleton |
| `SessionManager` | singleton |
| `StreamServer` | singleton |
| `StreamClient` | singleton |
| `IScreenCapturer` → `WgcCapturer` | singleton |
| `IVideoEncoder` → `MediaFoundationEncoder` | singleton |
| `IVideoDecoder` → `MediaFoundationDecoder` | singleton |
| ViewModels (`Broadcast`, `Receive`, `Log`, `Settings`, `Main`) | singleton |

3. Resolves the ViewModels and constructs `MainWindow`.

> Consequence of singletons: the **same** encoder/decoder/capturer instance is
> reused across broadcast start/stop and across receive sessions. State must be
> reset or disposed/re-initialized between sessions (the code disposes and re-creates
> the MF transforms on `InitializeAsync`, and `ReceiveViewModel` disposes the decoder
> on disconnect).

### 2.2 Configuration and settings

- `SettingsService` persists `AppSettings` to
  `%LOCALAPPDATA%\LanScreenStreaming\settings.json`.
- Defaults: `BroadcastSettings.Port = 9876`, `MaxClients = 20`;
  `EncodingSettings.Bitrate = 5_000_000`, `Framerate = 30`, `UseHardwareEncoding = true`,
  `Width/Height = null`; `ReceiveSettings.LastBroadcasterPort = 9876`, `AutoReconnect = true`.
- `SettingsService.CreateDefaultSettings()` sets Broadcast width/height to **800×450**
  and Framerate 20 (see §4.1 for the note on this default).
- `BroadcastViewModel` defaults are `Framerate = 20`, `Bitrate = 5` Mbps,
  `Width = 1280`, `Height = 720`, with a resolution list of 1280×720, 1600×900,
  1920×1080, 2560×1440.

### 2.3 Logging

- Serilog file + in-memory sink (above). `LoggingService` exposes the in-memory sink
  for export/clear and is used by `LogViewModel`.
- Log level is fixed to `Debug` in `App.xaml.cs` (not driven by `LogSettings`).

---

## 3. Presenter (broadcast) lifecycle

### 3.1 Startup flow

`BroadcastViewModel` constructor (`BroadcastViewModel.cs` L106–132):
- Subscribes to `SessionManager.SessionAdded/SessionRemoved` and
  `StreamServer.ClientConnected/ClientDisconnected/ClientStreaming`.
- Calls `InitializeAsync`: enumerates NICs (`LoadNetworkInterfaces`, prefers
  `Ethernet` then `Wi-Fi`), enumerates monitors (`LoadMonitorsAsync`, selects primary),
  loads saved settings, clamps invalid bitrate, picks a resolution option.

`StartBroadcastAsync` (`L310–419`):
1. Validate NIC selected, port, PIN (if required), bitrate, framerate, and
   **port availability** (`ValidationService.ValidatePortAvailabilityAsync`).
2. `StreamServer.StartAsync(ip, Port, pin, Width, Height, Framerate, Bitrate*1e6)`.
3. Set `IsBroadcasting = true`, `ServerEndpoint`, start `BroadcastLoopAsync`.
4. Persist settings.

`BroadcastLoopAsync` (`L443–516`):
1. `IVideoEncoder.InitializeAsync(Width, Height, Framerate, Bitrate*1e6, useHardware:true)`.
2. `IScreenCapturer.InitializeAsync(monitor, Framerate, Width, Height)` — note the
   capturer receives **native monitor size** as source and the **stream size** as output.
3. Subscribe `_screenCapturer.FrameCaptured += OnFrameCaptured`.
4. **Wait until `SessionManager.ActiveSessionCount > 0`** before starting capture.
5. `StartCaptureAsync()`, then idle (`Task.Delay(1000)`) until cancelled.

### 3.2 Per-frame broadcast path (hot path)

`OnFrameCaptured` (`L523–572`, `async void`):
1. `_frameGate.Wait(0)` — if the previous frame is still processing, the new frame is
   dropped immediately (bitmap disposed) and the method returns.
2. `_frameNumber++`.
3. `await Task.Run(() => _videoEncoder.EncodeAsync(frame, token))` — encoding off the
   capture thread.
4. Build a `VideoFramePacket { FrameNumber, CaptureTimestamp, IsKeyframe, Data }`.
5. `await _streamServer.BroadcastFrameAsync(videoPacket, token)`.
6. `finally`: dispose the captured `Bitmap`, `_frameGate.Release()`.

### 3.3 Stop / shutdown

- `StopBroadcastAsync` (`L597–642`): cancel `_broadcastCts`, await `_broadcastTask`,
  `StreamServer.StopAsync()`, dispose CTS.
- `StopCaptureAsync` (`L577–592`): unsubscribe, `StopCaptureAsync()`, dispose encoder.
- `Shutdown()` (`L648–663`): cancel CTS and fire-and-forget `StopAsync()` (used on app close).
- Keyframe on viewer join: `OnClientStreaming` (`L797–801`) calls
  `_videoEncoder.RequestKeyframe()`.

### 3.4 Administrative actions

`KickClientAsync`, `BlockClientAsync` (permanent IP block),
`TimeoutClientAsync` (timed IP block via `SessionManager.BlockIpAddressFor`, options
1/5/15/30/60 min). These act through `SessionManager`.

---

## 4. Viewer (receive) lifecycle

### 4.1 Connect flow

`ReceiveViewModel.ConnectAsync` (`ReceiveViewModel.cs` L129–201):
1. Validate IP (`ValidateIpAddress`, IPv4 only), port (1024–65535).
2. `ValidateNetworkReachabilityAsync(ip, port)` — a **TCP connect probe** with a 3 s
   timeout (this opens and immediately closes a TCP connection to the presenter).
3. `StreamClient.ConnectAsync(ip, port, pin, cancellationToken)`.
4. Persist last used IP/port.

`StreamClient.ConnectAsync` (`StreamClient.cs` L96–156):
1. `new TcpClient()` → `ConnectAsync(host, port)` → `GetStream()`.
2. `PerformHandshakeAsync(pin, token)`.
3. Start `ReceivePacketsAsync` background loop.
4. Heartbeat is **disabled** (commented out, L140–141).
5. Transition to `Streaming`.

### 4.2 Handshake (client side)

`PerformHandshakeAsync` (`L162–264`):
1. Send `Hello` (`Version "1.0.0"`, `Hostname`, `MaxWidth 1920`, `MaxHeight 1080`).
2. Receive `HelloAck`.
3. Optionally receive `AuthRequest` → send `AuthResponse { Pin }` → receive
   `AuthSuccess` or `AuthFailure` (throws `UnauthorizedAccessException`).
4. Receive `StreamConfig` → stored in `StreamConfig` property.

### 4.3 Receive → decode → display

`ReceivePacketsAsync` (`L270–361`):
- Loops `PacketSerializer.DeserializeAsync(_networkStream, ct)`.
- `VideoFrame` → `DeserializeVideoFrame` → raise `FrameReceived`.
- `Ping` → reply `Pong` (dead path today since heartbeat is disabled on both ends).
- `Bye` → `DisconnectAsync`.
- `IOException` / `SocketException` → `HandleConnectionLossAsync` (auto-reconnect).
- `InvalidDataException` (CRC/magic failure) → disconnect (does **not** resync).

`ReceiveViewModel.OnFrameReceived` (`L277–371`, `async void`):
1. `_decodeGate.Wait(0)` — drop the frame if the previous one is still decoding.
2. Lazily initialize the decoder from `StreamConfig` (defaults **800×450 @ 20 fps**
   if config is null).
3. `_videoDecoder.DecodeAsync(data, ct)`.
4. On the WPF dispatcher: create/reuse a `WriteableBitmap(w, h, Bgra32)` and
   `WritePixels(rawData, stride = w*4)`.
5. `finally`: update frame counter → `Framerate`; compute `Latency` from
   `DateTime.UtcNow - FramePacket.CaptureTimestamp` (see §7 for the clock caveat).

### 4.4 Disconnect / reconnect

- `DisconnectAsync` (`L462–492`): send `Bye`, `Cleanup()`, raise `Disconnected`.
- `HandleConnectionLossAsync` → `AutoReconnectAsync` (`L418–456`): exponential backoff
  1 s → 2 s → … capped at 60 s, re-calls `ConnectAsync` with cached host/port/pin.
- `ReceiveViewModel.OnDisconnected` (`L454–478`): resets bitmap, latency, framerate and
  disposes the decoder so a re-connect rebuilds from scratch.

---

## 5. Capture-to-display frame flow (one frame)

### 5.1 Presenter side

| # | Stage | File / method | Notes |
| --- | --- | --- | --- |
| 1 | Capture | `WgcCapturer.CaptureLoopAsync` | `new Bitmap(outW,outH,Format32bppArgb)` per frame |
| 2 | Scale | `WgcCapturer.CaptureScaled` | GDI `StretchBlt` from desktop DC, `HALFTONE`, source = monitor rect via `Left/Top`; fallback `CopyFromScreen` |
| 2b | Frame object | `CaptureLoopAsync` | `CapturedFrame { Bitmap, Width=outW, Height=outH, CaptureTimestamp=UtcNow.Ticks, FrameNumber }` |
| 2c | Frame pacing | `CaptureLoopAsync` | `Task.Delay(frameInterval - elapsed)` |
| 3 | Gate | `BroadcastViewModel.OnFrameCaptured` | `_frameGate.Wait(0)` → drop if busy |
| 4 | Encode | `MediaFoundationEncoder.EncodeAsync` | `bitmap.LockBits(Format32bppArgb)` → row-copy into reusable `_bgraBuffer` → `YuvConverter.BgraToNv12` |
| 5 | MF feed | `MediaFoundationEncoder.EncodeAsync` | `MFCreateMemoryBuffer` + `MFCreateSample` → `ProcessInput` (retry after `DrainOutput` on `MF_E_NOTACCEPTING`) |
| 6 | MF drain | `MediaFoundationEncoder.DrainOutput` | Creates an output sample if the MFT doesn't; concatenates NALs; prepends SPS/PPS on keyframes; IDR detected by scanning for NAL type 5 |
| 7 | Packet build | `BroadcastViewModel.OnFrameCaptured` | `VideoFramePacket` |
| 8 | Serialize | `SessionManager.BroadcastToAllAsync` | `PacketSerializer.SerializeVideoFrame` **once** for all sessions |
| 9 | Fan-out | `SessionManager.BroadcastToAllAsync` | filter sessions in `Streaming`/`Degraded`; `Task.WhenAll(EnqueueFrameAsync)` |
| 10 | Per-session queue | `ClientSession.EnqueueFrameAsync` | bounded `Channel<byte[]>(1, DropOldest, SingleReader)` |
| 11 | Socket write | `ClientSession.SendPacketsAsync` | `_networkStream.WriteAsync(packetBytes)` (TCP, `NoDelay=true`) |

### 5.2 Viewer side

| # | Stage | File / method | Notes |
| --- | --- | --- | --- |
| 12 | Read | `StreamClient.ReceivePacketsAsync` | `PacketSerializer.DeserializeAsync` |
| 13 | Parse | `PacketSerializer.DeserializeVideoFrame` | 17-byte prefix + `Data = span.ToArray()` (allocates per frame) |
| 14 | Event | `StreamClient` | `FrameReceived` |
| 15 | Gate | `ReceiveViewModel.OnFrameReceived` | `_decodeGate.Wait(0)` → drop if busy |
| 16 | Decode feed | `MediaFoundationDecoder.DecodeAsync` | `MFCreateMemoryBuffer` + sample → `ProcessInput` |
| 17 | Decode drain | `MediaFoundationDecoder.DrainOutput` | Handles `MF_E_TRANSFORM_STREAM_CHANGE` by re-negotiating NV12 output |
| 18 | Convert | `MediaFoundationDecoder.ConvertSample` | copy NV12 → reusable `_nv12Buffer`; `YuvConverter.Nv12ToBgra` → reusable `_bgraBuffer` |
| 19 | Present | `ReceiveViewModel.OnFrameReceived` | dispatcher: reuse `WriteableBitmap` + `WritePixels` |

### 5.3 Frame boundaries / ordering / failure handling

- **Frame boundary**: defined by the packet header `PayloadLength` on the TCP stream.
  A video frame is **one** packet (no application-level fragmentation).
- **Ordering**: guaranteed by TCP per connection. The 4-byte `Sequence` field is a
  process-wide counter (`PacketSerializer._sequenceNumber`, `static`), **not** a
  per-stream number, so it is not usable for per-viewer loss/reorder detection.
- **Splitting large frames**: the frame is written as one contiguous byte array; TCP
  itself segments it. No RTP-style fragmentation exists.
- **Failure handling — presenter**: encode/packet errors are logged and the frame is
  dropped; a failed socket write faults the session's send task and the session is
  disposed. `SessionManager.BroadcastToAllAsync` wraps fan-out in try/catch and logs.
- **Failure handling — viewer**: CRC/magic failure ⇒ disconnect (no resync);
  IO/socket failure ⇒ auto-reconnect with backoff.

---

## 6. Current network transport audit (Section 6.1 answers)

### A. Current transport

- **Protocol**: a **single custom binary protocol over TCP** for *everything*
  (control + video). No UDP, no HTTP, no WebSockets, no SignalR, no named pipes.
- **Channels**: control messages and video frames **share one TCP connection**
  per viewer. There is **no separate media channel**.
- **Port / endpoint**: one configurable TCP port, default **9876**. Bind address is
  the selected NIC IPv4 address. The viewer supplies the presenter IP manually.
- **Discovery**: none (manual IP entry). `ValidateNetworkReachabilityAsync` performs a
  TCP connect probe, i.e. an extra short-lived TCP connection before the real one.
- **Framing / serialization**:
  - Fixed **24-byte header**: `Magic u16 = 0x4C53 ("LS")`, `Version u8 = 0x01`,
    `Type u8`, `Sequence u32`, `Timestamp i64` (UTC ticks), `PayloadLength u32`,
    `CRC32 u32`. Little-endian. CRC32 is computed over header (with CRC field zeroed)
    + payload.
  - **Control packets**: payload is **UTF-8 JSON** (`PacketSerializer.Serialize<T>` /
    `DeserializePayload<T>` via `System.Text.Json`).
  - **Video packets**: payload is a **compact binary** structure — 17-byte prefix
    (`FrameNumber i64`, `CaptureTimestamp i64`, `Flags u8` with bit0 = keyframe) +
    raw Annex-B H.264 bytes (`SerializeVideoFrame` / `DeserializeVideoFrame`).
  - `PacketType` enum 0x01…0x0C: `Hello, HelloAck, AuthRequest, AuthResponse,
    AuthSuccess, AuthFailure, StreamConfig, VideoFrame, Ping, Pong, Stats, Bye`.
  - `Socket.NoDelay = true` on every session (Nagle disabled).

### B. Viewer registration and session lifecycle

- No presenter discovery. The viewer types the IP; the presenter simply listens.
- **Join request**: `Hello`. **Validation**: optional PIN comparison; plus server-side
  IP block list and rate limiting.
- **Server accept/reject** (`SessionManager.CreateSessionAsync`, `StreamServer.HandleSessionAsync`):
  - reject if IP is in `_blockedIpAddresses`;
  - reject if rate limit exceeded (`MaxConnectionAttemptsPerMinute = 5`/IP, then a
    `TemporaryBlockDurationMinutes = 5` temporary block);
  - reject if `_sessions.Count >= MaxClients` (**20**);
  - otherwise create `ClientSession`, raise `SessionAdded`.
- **Identity**: `ClientSession.SessionId` = first 8 hex chars of `Guid.NewGuid()`,
  recreated per connection. No persistent viewer identity; no viewer name.
- **Stream configuration exchange**: server sends `StreamConfigPacket`
  (`Width, Height, Framerate, Bitrate, Codec="H.264"`) right before `Streaming`.
- **Leave**: viewer sends `Bye`; server sends `Bye` on disconnect.
- **Timeout detection**: **heartbeat is disabled on both ends** (`ClientSession` ctor
  and `HeartbeatMonitorAsync` return immediately; `StreamClient` heartbeat commented
  out). Liveness is effectively detected only when a TCP read/write fails. There is no
  stalled-viewer timeout.
- **Reconnection**: viewer-only, exponential backoff 1→60 s (`StreamClient.AutoReconnectAsync`).
- **Cleanup**: `ClientSession.Dispose` cancels `_cts`, completes the channel, waits for
  the send task, closes stream + client, raises `Disconnected`, and
  `SessionManager.OnSessionDisconnected` removes it and raises `SessionRemoved`.

**State machine** (`Protocol/ConnectionState.cs`): enum `Disconnected, Connecting,
Handshaking, Authenticating, Streaming, Degraded, Closing, Error, Reconnecting`, with
explicitly allowed transitions. `(Disconnected → Handshaking)` and
`(Handshaking → Streaming)` are allowed (the former was added to fix a
silent-drop bug where the server session stayed `Disconnected`). `ClientSession.SetState`
logs a **warning** and refuses invalid transitions.

### C. Frame sending and receiving

Traced in §5. Additional facts:

- The server **serializes the frame once** and enqueues the same `byte[]` to all
  sessions (read-only sharing; safe).
- Each session owns: a bounded depth-1 channel (`DropTheOldest`, single reader) and a
  dedicated `SendPacketsAsync` loop ⇒ no serial wait across viewers, and a slow viewer
  is bounded to a 1-frame backlog.
- The viewer's `ReceivePacketsAsync` and `ReceiveViewModel.OnFrameReceived` are
  inline in the receive loop path (the handler is `async void`, so decode happens
  asynchronously, but it is driven by the network event).

### D. Implementation and lifecycle details

- **Sockets**: `TcpListener` (backlog 20) in `StreamServer`; `TcpClient` per session
  (server) and one `TcpClient` (viewer). `NoDelay=true` on sessions.
- **Loops**: server `AcceptClientsAsync`; per-session `SendPacketsAsync`; viewer
  `ReceivePacketsAsync`.
- **Cancellation**: `StreamServer._cts`, `ClientSession._cts`, `StreamClient._cts`,
  `BroadcastViewModel._broadcastCts`, `ReceiveViewModel._connectCts`.
- **Queues / buffer ownership**: depth-1 channel per session; encoder/decoder reuse
  internal BGRA/NV12 buffers; `CapturedFrame.Bitmap` ownership is transferred to
  `OnFrameCaptured` which disposes it.
- **Timeouts / retries / reconnect**: viewer auto-reconnect (backoff); no server-side
  stall timeout; no retry of a failed write.
- **Interfaces**: `IScreenCapturer`, `IVideoEncoder`, `IVideoDecoder`. **No transport
  interface** — `StreamServer`/`StreamClient` are concrete classes.
- **Tests / logging**: see §8 / §2.3.

---

## 7. Existing performance bottlenecks (code-inspection findings)

No in-repo benchmark harness or recorded baseline exists (**UNKNOWN** until measured).
Findings below are supported by code inspection and must be validated by measurement
before optimization.

1. **Hardware encoding is not actually active.** `MediaFoundationEncoder` always sets
   `IsHardwareAccelerated = false` (L156) and enumerates with
   `EnumFlag.EnumFlagSyncmft` (L93). Hardware encoders (e.g. Intel Quick Sync / NVENC)
   are typically **asynchronous** MFTs and are excluded by the sync-only flag. This
   contradicts `EncodingSettings.UseHardwareEncoding = true` and is the single largest
   suspected CPU cost. Same pattern in `MediaFoundationDecoder` (L75, L134).
2. **Per-frame allocations** in the hot path:
   - `new Bitmap(...)` per captured frame (`WgcCapturer` L207).
   - `MFCreateMemoryBuffer` + `MFCreateSample` per frame (encoder L269–281, decoder L241–253).
   - `SerializeVideoFrame` allocates a fresh buffer per frame (server, once/frame).
   - `DeserializeVideoFrame` allocates `Data = span.ToArray()` per frame (viewer).
   - `PacketSerializer.DeserializeAsync` allocates header + payload + `dataToCrc`
     (double copy) per packet.
   - `YuvConverter.BgraToNv12` allocates `xMap`/`yMap` **per call** (per frame) — the
     comment claims up-front precompute, but the arrays are rebuilt on every frame.
   These create Large-Object-Heap churn (≈3 MB/frame at 720p, ≈8 MB at 1080p) and GC
   pauses that surface as dropped frames/latency spikes.
3. **Capture is GDI, not WGC.** `WgcCapturer` uses `StretchBlt` from the desktop DC.
   It creates a D3D11 device but never uses it, and `ReleaseComObject` is a **no-op**
   (L371–375) ⇒ the D3D device is leaked on dispose. GDI `StretchBlt` may fail or be
   slow on protected/GPU-heavy content; scaling occurs on the CPU/GDI path.
4. **Latency metric clock caveat.** `ReceiveViewModel` computes
   `Latency = UtcNow - FramePacket.CaptureTimestamp`. This is valid **only** when
   presenter and viewer share the same clock (i.e. same machine). Across machines the
   value is meaningless because the clocks are not synchronized — the UI nevertheless
   labels it "Latency". It also uses `DateTime.UtcNow` rather than a monotonic clock.
   (Rule 17.)
5. **No heartbeat / liveness.** Both heartbeat monitors are disabled, so a silently
   dead viewer (e.g. pulled cable with an idle send queue) may linger until the next
   write fails; there is no present-server timeout and no `Degraded` transition in
   practice. Dead code remains (`ClientSession.HeartbeatMonitorAsync` has unreachable
   code after `return`; `StreamClient._heartbeatTask` is never assigned).
6. **60 FPS at 1080p is unlikely on this CPU-only path.** The pipeline is
   CPU-bound (GDI capture → row copy → BGRA→NV12 → software H.264) and the encode is
   serialized by `_frameGate`; `Task.Delay` pacing cannot compensate for a per-frame
   cost above ~16.7 ms.
7. **`Task.Delay` pacing drift.** Frame pacing uses `Task.Delay(frameInterval - elapsed)`
   which has ~15 ms timer resolution on Windows, limiting reliable >60 FPS pacing.
8. **Shared static sequence counter.** `PacketSerializer._sequenceNumber` is process
   global and shared across all sessions, so `Packet.Sequence` cannot be used for
   per-stream loss/reorder detection.
9. **Dead code / dead dependency.** `Core/Class1.cs` placeholder; `FFMediaToolkit`
   and `FFmpeg.AutoGen` referenced but unused; commented heartbeat code; `_lastPingTimestamp`
   unused in the viewer.
10. **Potential double-dispose of decoder.** `IVideoDecoder`/`MediaFoundationEncoder`
    are singletons; `ReceiveViewModel.DisconnectAsync` and `OnDisconnected` both call
    `_videoDecoder.Dispose()` guarded by `_decoderInitialized`. `MediaFoundationDecoder.Dispose`
    is not idempotent-safe in shape (it null-checks fields, so re-entry is tolerated),
    but `MFStartup`/`MFShutdown` are called on each init/dispose — repeated
    init/dispose cycles across sessions must be verified for balance.

---

## 8. Existing tests and build status

### 8.1 Test inventory (18 tests)

`lanscreenstreaming.tests/ProtocolAndCodecRoundTripTests.cs` (10 tests):
- `H264_Encoder_Then_Decoder_ProducesAReconstructedFrame`
- `H264_Encoder_EmitsPeriodicKeyframes` (≥2 keyframes in 90 frames)
- `BgraToNv12_Then_Nv12ToBgra_PreservesColorsWithinTolerance` (16×16, ±4)
- `SerializeVideoFrame_RoundTrips_WithBinaryPayload`
- `DeserializeAsync_ThrowsOnCorruptedPayload` (CRC validation)
- `SerializeVideoFrame_WritesLittleEndianHeader`
- `H264_Encoder_ProducesFrames_AtStreamResolutions` (1280×720@30, 1920×1080@60)
- `EndToEnd_ServerBroadcasts_ClientReceivesAndDecodes` (loopback, real TCP + MF decode)

`lanscreenstreaming.tests/SettingsSerializationTests.cs` (8 tests): default values and
JSON round-trip for all settings models.

### 8.2 Build & test results (measured, this audit)

```
dotnet build LanScreenStreaming.slnx -c Release   → Build succeeded. 0 Error(s), 45 Warning(s)
dotnet test  LanScreenStreaming.slnx -c Release   → Passed! Failed: 0, Passed: 18, Skipped: 0, Total: 18
```

Warnings are dominated by `CA1416` (Windows-only drawing/D3D call sites) plus
`CS8604` (possible null arg to `PerformHandshakeAsync`), `CS0162` (unreachable code in
`ClientSession`), `CS0649` (`StreamClient._heartbeatTask` never assigned).

### 8.3 Publish process

Prior sessions published a self-contained single-file `win-x64` build to
`d:\VMax\publish`. No committed publish profile was found in the audit
(**UNKNOWN** whether it is scripted or ad-hoc).

---

## 9. Risks and unknowns

| # | Item | Status | Impact on migration |
| --- | --- | --- | --- |
| R1 | No in-repo performance baseline (FPS/latency/CPU/bitrate) | **UNKNOWN** | Must measure before/after; Step 3 requires it |
| R2 | Hardware encoder path never activated (sync-only MFT flag) | Confirmed by code | Upload/RTP work assumes "encode once"; verify encoder identity first |
| R3 | Heartbeat disabled both ends; no stall timeout | Confirmed by code | RTP media plane will need its own liveness/recovery design |
| R4 | Cross-machine latency metric is invalid as measured | Confirmed by code | Define a clock methodology before claiming end-to-end latency |
| R5 | GDI capture; D3D device leaked; `WgcCapturer` name is misleading | Confirmed by code | Capture replacement is in-scope but gated behind evidence |
| R6 | `FFMediaToolkit`/`FFmpeg.AutoGen` unused | Confirmed by audit | Removing changes publish output; out of scope for Step 1 |
| R7 | Solution path case mismatch (`LanScreenStreaming.Tests` vs `lanscreenstreaming.tests`) | Confirmed | Cosmetic; fix when convenient |
| R8 | `MFStartup`/`MFShutdown` balance across repeated init/dispose | **UNKNOWN** | Verify to avoid MF lifecycle bugs |
| R9 | Switch model / link speed / IGMP support | **UNKNOWN** | RTP/UDP + multicast feasibility (Rule 16) |
| R10 | Whether protected content / DRM desktops break GDI capture on target machines | **UNKNOWN** | Affects capture reliability |
| R11 | Behavior with 10 real concurrent viewers | **UNKNOWN** | Phase 1 load tests required |
| R12 | `.kiro/specs/lan-screen-streaming-wpf/` older spec exists | Present | Context only; superseded by this prompt |

---

## 10. What must remain compatible (for the migration design)

- The **presenter/viewer workflows**: manual IP entry, optional PIN, monitor/resolution
  selection, start/stop, kick/block/time-out, connected-clients list.
- The **settings model** (`AppSettings` + sub-models) and its JSON file location.
- The **session semantics**: ephemeral per-connection `SessionId`, `MaxClients = 20`,
  IP block list + rate limiting, `StreamConfig` exchange.
- The **H.264 pipeline contracts**: `EncodedFrame` (Annex-B, IDR detection, SPS/PPS
  prefix on keyframes) and the BGRA↔NV12 converter with its tests.
- The **DI shape** and the existing interfaces (`IScreenCapturer`, `IVideoEncoder`,
  `IVideoDecoder`).

---

## 11. Recommended next step

Complete **Step 2 — Network Transport Migration Design** (Section 6) using this audit,
then **stop and present for approval** before any transport change:
`Network Transport Migration Design.md`.
