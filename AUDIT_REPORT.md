# LanScreenStreaming — Deep Code Audit Report

Scope: end-to-end pipeline `Capture → Encode → Packetize → Send → Receive → Reassemble → Decode → Render`,
memory/allocation behavior, RTP reliability, multi-client scaling, Media Foundation usage,
metrics, security, and connection lifecycle.

Status legend: **[BUG]** confirmed defect · **[RISK]** potential issue needing measurement · **[OPT]** optimization opportunity.

---

## 1. End-to-End Pipeline Trace (as built)

```
WgcCapturer (GDI StretchBlt, pool of 2 Bitmaps)
  → OnFrameCaptured: lock + replace _latestFrame + AutoResetEvent   (BroadcastViewModel)
  → EncodeLoopAsync (single worker): EncodeAsync → BroadcastFrameAsync
       └─ MediaFoundationEncoder.EncodeAsync  (fully synchronous CPU work)
            LockBits → Marshal.Copy BGRA → _bgraBuffer
            → YuvConverter.BgraToNv12 (Parallel.For ≥360p)
            → Marshal.Copy NV12 → IMFMemoryBuffer → IMFSample
            → ProcessInput / ProcessOutput → MemoryStream → ToArray()
            → EncodedFrame { Data: byte[] (Annex-B H.264) }
  → SessionManager.BroadcastToAllAsync
       └─ per session: MediaSender.SendAccessUnitAsync  (RtpMediaSender | TcpMediaSender)
            RtpMediaSender: RtpPacketizer.Packetize  ← CPU work ON THE ENCODE THREAD
                          → Channel<List<byte[]>> depth 4 → send loop → UdpClient
            TcpMediaSender: SerializeVideoFrame → ClientSession channel depth 1 → TCP

Viewer:
  RtpMediaReceiver.ReceiveLoopAsync (single UDP reader)
    → RtpReceiver.Process (reorder buffer, FU-A/STAP-A reassembly → Annex-B byte[])
    → AccessUnitReceived → StreamClient.FrameReceived
    → ReceiveViewModel.OnFrameReceived → _pendingAus queue (max 6)
    → DecodeLoopAsync → MediaFoundationDecoder.DecodeAsync (synchronous)
       → NV12 → YuvConverter.Nv12ToBgra → _bgraBuffer (reused)
    → Buffer.BlockCopy → _displayScratch → Dispatcher.InvokeAsync → WriteableBitmap.WritePixels
```

Thread ownership is clean: capture thread, encode thread, per-sender UDP loops, per-client TCP send loop,
receiver UDP loop, decode loop, WPF dispatcher. Backpressure exists at every hop (latest-frame-wins,
AU queues, drop-oldest channels). The main structural problem is **where CPU work runs**, detailed below.

---

## 2. Findings — Report 1 (Actual Code Findings)

### CRITICAL

#### C1. No encryption; PIN and video are plaintext on the wire [BUG/security]
- `AuthResponsePacket.Pin` is serialized as JSON and sent over plain TCP (`AuthPackets.cs:34`, `StreamClient.cs:249-255`).
- H.264 payloads (RTP and TCP) are unencrypted; CRC32 is integrity-only and trivially recomputed.
- `AuthRequestPacket.Challenge` / `ChallengeResponse` fields exist but are never populated or verified (`StreamServer.cs:253-256` sends only `PinRequired = true`; comparison is `authResponse.Pin != _pin` at `StreamServer.cs:275`).
- Impact: anyone on the LAN (or upstream of a Wi-Fi hop) can read the PIN, inject frames, or view the stream.
- Fix: TLS via `SslStream` for the control/TCP plane; for RTP use SRTP or an authenticated-encryption scheme keyed from the PIN/session. Do not hand-roll crypto.

#### C2. Unbounded `payloadLength` allocation — remote memory DoS [BUG]
- `PacketSerializer.DeserializeAsync` reads `payloadLength` from the wire and immediately executes `new byte[payloadLength]` (`PacketSerializer.cs:102`) with no upper bound. A 4-byte header claiming 4 GB forces a 4 GB allocation per packet; repeated packets exhaust memory.
- Fix: reject `payloadLength > MaxPacketPayload` (e.g. 8–16 MB; largest legitimate frame is a 1080p IDR, typically < 1 MB) **before** allocating. Also cap total buffered reads.

#### C3. Handshake has no timeout; half-open sessions consume client slots [BUG]
- `StreamServer.HandleHandshakeAsync` awaits `Hello`, `AuthResponse`, and (non-RTP) nothing else with **no cancellation/timeout** — only the `MediaReady` wait has a 10 s timeout (`StreamServer.cs:373-410`).
- `SessionManager.CreateSessionAsync` inserts the session into `_sessions` **before** the handshake completes (`SessionManager.cs:140`), and `MaxClients` counts these half-open sessions.
- Impact: a client that connects and sends nothing holds a slot forever; ~5 idle TCP connections exhaust the default viewer limit (slow-loris style). No PIN → no auth barrier at all.
- Fix: wrap the whole handshake in a `CancellationTokenSource` timeout (e.g. 10–15 s); only count fully-authenticated sessions toward `MaxClients`, or expire handshaking sessions.

#### C4. RTP media plane is unauthenticated — spoofing/injection [RISK→BUG on untrusted LAN]
- `RtpMediaReceiver` filters only by SSRC (`RtpMediaReceiver.cs:236-241`). SSRC is sent in cleartext `StreamConfig` and generated with `Random.Shared` (`StreamServer.cs:415`) — predictable and spoofable.
- Any host that learns IP:port + SSRC can inject valid-looking RTP (garbage NALs → decoder errors; or a forged IDR). There is no replay protection (sequence numbers are accepted from any starting point — `_nextExpected` initializes to the first seen packet, `RtpReceiver.cs:118-122`).
- Fix: at minimum use `RandomNumberGenerator` for SSRC and validate the first-seen sequence window; properly, add SRTP/DTLS-SRTP or an HMAC per packet derived from a session key established during the (encrypted) handshake.

### HIGH

#### H1. RTP packetization runs on the encode thread, once per viewer [BUG/perf]
- `RtpMediaSender.SendAccessUnitAsync` is synchronous CPU work (full `RtpPacketizer.Packetize`) invoked inline from `SessionManager.BroadcastToAllAsync` (`SessionManager.cs:334`), which is awaited on the encode loop thread (`BroadcastViewModel.cs:689`).
- `Packetize` → `Rtp.SplitAnnexB` allocates a `List<byte[]>` and `ToArray()` **copies every NAL**, then allocates a new `byte[]` per RTP packet. For a 1080p keyframe (~200–500 KB) that is ~200–400 packet allocations **per viewer per keyframe**, all serialized on the single encode thread.
- Impact: with 5 viewers, encode-loop time multiplies; capture frames are dropped (`DroppedRawFrames`) and latency rises exactly when a keyframe burst happens (new viewer join, loss recovery).
- Fix: give each `RtpMediaSender` its own bounded `Channel<EncodedFrame>` and packetize on its own send loop (or `Task.Run` per sender). Better: split Annex-B **once per broadcast** into a shared `IReadOnlyList<byte[]>` of NAL units; each sender then only wraps RTP headers + fragments (still per-viewer, but avoids re-splitting and re-copying the AU).

#### H2. Dead viewers are never detected on the RTP path [BUG/reliability]
- `ClientSession.HeartbeatMonitorAsync` is disabled — it returns `Task.CompletedTask` (`ClientSession.cs:374-381`, comment: "DISABLED to fix connection instability").
- On the RTP path the only liveness signals are: TCP control-loop reads (client→server packets), and `RtpMediaSender`'s UDP send loop which stops only on `SocketException`/`ObjectDisposedException` (`RtpMediaSender.cs:143-149`). `UdpLan.Configure` explicitly disables `SIO_UDP_CONNRESET` (`UdpLan.cs:28`), so sends to a vanished viewer **succeed silently forever** — Windows will not report port-unreachable.
- Result: a viewer that loses network keeps its session in `Streaming` state indefinitely; its queue fills, drops AUs, and fires `KeyframeRequired` → the encoder is asked for IDR every 400 ms (gate-limited) for a dead viewer, spiking bitrate for everyone.
- Fix: reintroduce a lightweight liveness check that does not depend on the broken heartbeat: e.g. periodic `Ping` over the TCP control channel with pong-timeout → `Degraded`/disconnect; and/or RTCP receiver reports / sender-side timeout when no RTP receiver traffic is expected. Investigate why heartbeat caused instability before re-enabling (likely the missing `Degraded` transition or ping writes racing `_writeLock` — the lock now exists, so the original race may already be fixed).

#### H3. Per-packet allocations in `RtpReceiver` [OPT/perf]
- `Process` allocates: `payload.ToArray()` per packet (`RtpReceiver.cs:146`), a `PendingPacket`, a `List<byte[]>` result per call (`RtpReceiver.cs:106`), plus `MemoryStream` growth and `ToArray()` per completed AU (`RtpReceiver.cs:319,332`).
- At ~5 Mbps / 1200-byte packets ≈ 500+ packets/s per viewer, this is steady gen-0 pressure; keyframe bursts are worse.
- Also `_recentlyConsumed.RemoveWhere(...)` scans the whole duplicate window on **every consumed packet** (`RtpReceiver.cs:364`) — O(window) per packet.
- Fix: rent packet payloads from `ArrayPool<byte>` (return after `ConsumePacket`), reuse a single `List<byte[]>` result buffer, replace `RemoveWhere` with a queue-based sliding window.

#### H4. Multiple full-frame copies per encoded frame [OPT/perf]
`MediaFoundationEncoder.EncodeAsync` performs, per frame:
1. `Marshal.Copy` LockBits → `_bgraBuffer` (full frame)
2. `BgraToNv12` reads `_bgraBuffer`, writes `_nv12Buffer`
3. `Marshal.Copy` `_nv12Buffer` → IMF memory buffer (full frame again)
4. Output chunks → `MemoryStream` → `ToArray()` (copy)
5. Keyframes: `sequenceHeader + body` combined copy

Decoder side mirrors this (NV12 copy → BGRA buffer → `Buffer.BlockCopy` to `_displayScratch` → `WritePixels`).
At 720p30 that's ~8–10 MB/s of avoidable memcpy per direction. Not catastrophic on modern CPUs but measurable; combined with H1 it is the main CPU cost besides MF itself.
- Fix (incremental): write LockBits rows directly into a pooled buffer; use `IMFMediaBuffer` wrapping or `MFCreateMemoryBuffer` + `Lock`/`memcpy` is already minimal — the wins are: avoid `MemoryStream` (size the output buffer from `outputInfo.Size`), avoid the scratch copy on the viewer (see M3), and consider `ArrayPool` for `EncodedFrame.Data` only if ownership is clearly single-consumer (it is not — N viewers share it, so keep it immutable; pooling is unsafe here).

#### H5. `EncodedFrame.Data` is shared across viewers — good, but lifetime must stay immutable [confirmed OK / guard]
- `BroadcastToAllAsync` hands the same `EncodedFrame` to every sender. `RtpPacketizer`/`SplitAnnexB` only read it — safe today.
- Risk: any future "optimization" that pools or mutates `Data` will corrupt all viewers. Document/enforce immutability (e.g. wrap in `ReadOnlyMemory<byte>`).

### MEDIUM

#### M1. Sequence numbers are process-global, not per-connection [BUG/minor]
- `PacketSerializer._sequenceNumber` is `static` (`PacketSerializer.cs:13`) shared by every session, direction, and packet type. Receivers cannot use it for ordering/dedup; it also leaks cross-session correlation. Fix: per-`ClientSession`/per-`StreamClient` counter.

#### M2. `RtpReceiver` gap jump trusts far-future sequence numbers [RISK]
- A single packet with a sequence far ahead makes `_nextExpected` jump (`RtpReceiver.cs:194-200`), counting thousands of "lost" packets and forcing keyframes. Gate limits IDR rate to 400 ms, but stats are poisoned and a spoofed packet can stall the stream. Fix: clamp forward jumps (e.g. ignore packets > N ahead of `_nextExpected`, N ≈ 2× reorder buffer or a few hundred) — standard RFC 3550-style validation.

#### M3. Viewer render path has a scratch-buffer race [BUG]
- `DecodeAndPresentAsync` copies `decodedFrame.RawData` → `_displayScratch`, then `Dispatcher.InvokeAsync` blits `_displayScratch` (`ReceiveViewModel.cs:556-591`). The decode loop can start the next frame and overwrite `_displayScratch` **before** the queued dispatcher blit runs → tearing / duplicated frames under UI load. `_blitBusy` only prevents overlapping blits, not overwrite-before-blit.
- Fix: double-buffer `_displayScratch` (two arrays, alternate per frame) or pass the buffer reference captured at enqueue time with a small pool of 2–3 buffers.

#### M4. Decoder reuses `_bgraBuffer` and hands it out as `DecodedFrame.RawData` [RISK]
- `MediaFoundationDecoder.ConvertSample` returns the shared `_bgraBuffer` (`MediaFoundationDecoder.cs:522-530`). Safe only because the single decode loop + immediate copy exists; any second consumer or async decode would race. Document or return a copy/`ReadOnlyMemory` with explicit ownership.

#### M5. `ClientSession.Dispose` blocks up to ~11 s on `.Wait()` [RISK]
- `_sendTask.Wait(5s)`, `_heartbeatTask.Wait(5s)`, `_controlTask.Wait(1s)`, `MediaSender.DisposeAsync().Wait(2s)` (`ClientSession.cs:480-514`). Called from `DisconnectAsync`, which can run on the session's own control-loop thread (guarded for `_controlTask` only). A UI-initiated kick/disconnect can stall a thread-pool/UI thread for seconds.
- Fix: make disposal fully async (`await` the tasks) or fire-and-forget with logging; never `.Wait()` on async paths.

#### M6. Encoder forces `SetOutputType` renegotiation every GOP fallback [RISK]
- `RestartSequence` runs every `_keyframeIntervalFrames` (= fps, ~1 s). It prefers `ICodecAPI` force-keyframe, but if that fails it calls `SetOutputType` every second (`MediaFoundationEncoder.cs:853-857`) — renegotiating the output type mid-stream can cause `MF_E_TRANSFORM_STREAM_CHANGE` stalls or glitches on some MFTs.
- Fix: log how often the fallback path is taken; if frequent, raise keyframe interval or fix the CodecAPI path instead of renegotiating.

#### M7. `RtpMediaReceiver` loop allocates a `Task.Delay` + `Task.WhenAny` per iteration [OPT/minor]
- `ReceiveLoopAsync` creates `Task.Delay(FlushInterval)` every loop turn (~33/s idle, more under load) (`RtpMediaReceiver.cs:185`). Small but constant; a periodic `PeriodicTimer` or a single reusable delay would be cleaner. Low priority.

#### M8. `WgcCapturer` is GDI, not WGC; per-frame `Graphics.FromImage` [OPT]
- Despite the name, capture is `StretchBlt` via `Graphics.FromImage(bitmap).GetHdc()` **allocated every frame** (`WgcCapturer.cs:323`). GDI+ object churn per frame; also `Dispose()` fire-and-forgets `StopCaptureAsync` then releases the bitmap pool — a capture in flight can touch a disposed `Bitmap`.
- Fix: cache a `Graphics` per pooled bitmap (or use `Graphics.FromImage` once per slot), and make `Dispose` await stop before `ReleasePool`.

#### M9. TCP media path serializes per client [OPT]
- `TcpMediaSender.SendAccessUnitAsync` calls `SerializeVideoFrame` per session (`TcpMediaSender.cs:37`) — N copies of header+payload assembly per frame (payload `data.CopyTo` per client). Acceptable for fallback path; if TCP is ever primary, serialize once and share the byte[] (it is read-only on the wire).

#### M10. `DeserializeVideoFrame` copies payload again [OPT/minor]
- `span.Slice(...).ToArray()` (`PacketSerializer.cs:227`) — one extra full-frame copy per received TCP frame. Could return `ReadOnlyMemory<byte>`/slice semantics if the packet buffer lifetime allows.

### LOW

- **L1.** Control-plane payloads use JSON+UTF8 per packet — fine at this rate; binary would save ~100–300 B/packet. Not worth changing now.
- **L2.** `RtpMediaReceiver.HandleDatagram` parses the RTP header, then `RtpReceiver.Process` parses it again — double parse per packet. Trivial.
- **L3.** `SessionManager.CheckRateLimit` mutates a `List<DateTime>` inside `ConcurrentDictionary` without locking the list itself (`SessionManager.cs:279-288`) — `AddOrUpdate` factory runs under the dictionary's bucket lock in practice, but the pattern is fragile; a `ConcurrentQueue` or lock would be safer.
- **L4.** `StreamClient.AutoReconnectAsync` has no max-attempts cap (backs off to 60 s and retries forever) — probably intended, but a "give up after N minutes" option may be desirable.
- **L5.** `ReceiveViewModel` "Latency" metric is decode-pipeline ms, not network latency — label it accordingly (see §6).
- **L6.** `PacketSerializer.Serialize` uses `MemoryStream`+`BinaryWriter` for control packets — small allocations per control packet; negligible.

---

## 3. Report 2 — Prioritized Improvement Plan

| Pri | Item | Type | Effort | Impact |
|---|---|---|---|---|
| P0 | C2 payload-length cap | Bug fix | XS | Prevents remote OOM |
| P0 | C3 handshake timeout + session accounting | Bug fix | S | Prevents slot exhaustion |
| P0 | C1 TLS/SRTP decision + implementation | Security | L | Protects PIN + video |
| P1 | H2 viewer liveness on RTP path | Reliability | M | Stops dead-viewer bitrate waste |
| P1 | H1 move packetization off encode thread; share NAL split per AU | Perf | M | Biggest multi-viewer win |
| P1 | H3 ArrayPool + reuse in RtpReceiver | Perf | S | Cuts per-packet GC |
| P2 | M3 double-buffer display scratch | Bug fix | XS | Removes tearing |
| P2 | M1 per-connection sequence numbers | Correctness | S | Enables real ordering checks |
| P2 | M2 clamp sequence forward-jumps | Robustness | XS | Anti-spoof/stat integrity |
| P2 | M5 async disposal in ClientSession | Reliability | S | Removes UI stalls |
| P3 | H4/H5 buffer-copy reduction, M4/M6/M8/M9/M10 | Perf | M | Incremental CPU wins |
| P3 | C4 SRTP/DTLS + CSPRNG SSRC | Security | L | Full media-plane security |

---

## 4. Report 3 — Architecture Recommendations

### Proposed sender-side pipeline (per viewer isolation, encode thread unblocked)

```
EncodeLoop (single thread)
  → EncodedFrame (immutable byte[])
  → BroadcastToAllAsync:
       split Annex-B ONCE → IReadOnlyList<byte[]> nalsShared   (new: NalSplitter)
       for each session: sender.Enqueue(nalsShared, isKeyframe, timestamp)  // non-blocking TryWrite

RtpMediaSender (per viewer, own thread)
  → Channel<AU> depth ~2–4, FullMode=Wait → on overflow drop oldest AU + keyframe request
  → packetize+fragment on ITS thread → UDP send loop (batch SendAsync per AU)
```

- **Thread ownership**: encode thread only encodes + enqueues; each viewer's sender owns packetization and socket I/O → a slow viewer costs only its own thread.
- **Queue policy**: keep depth small (2–4 AUs); drop-oldest-whole-AU is correct (never partial).
- **Buffer ownership**: `EncodedFrame.Data` immutable and shared; NAL split produces per-AU `byte[]` slices that are read-only and shared across viewers (safe: packetizers only read). Do **not** pool these — lifetime is "until all senders dequeued", which is unbounded.
- **Backpressure**: sender queue full → drop AU + `KeyframeRequired` (existing gate throttles IDR to 400 ms — keep).
- **Client isolation**: already good (per-session sender, per-session SSRC/seq); keep.

### Receiver side (keep, with fixes)
- Keep single UDP reader + `RtpReceiver` reassembler; add ArrayPool for packet payloads and clamp forward jumps (M2).
- Keep `_pendingAus` bounded queue; fix scratch race with double buffering (M3).

### Control plane
- Add handshake timeout (C3); consider per-session sequence counter (M1); plan TLS upgrade path (C1) — `SslStream` wraps `NetworkStream` with minimal code churn since all I/O already goes through `ClientSession._networkStream` / `StreamClient._networkStream`.

---

## 5. Report 4 — Implementation Phases (proposed order)

1. **Phase A — Safety fixes (no behavior change)**: C2 payload cap, C3 handshake timeout, M1 per-session sequence, M2 seq clamp, M3 double buffer. All small, testable.
2. **Phase B — Reliability**: H2 liveness (control-channel ping/pong or RTCP), M5 async dispose, M6 keyframe-path investigation.
3. **Phase C — Performance**: H1 sender-side packetization + shared NAL split, H3 pooling in RtpReceiver, M7/M9/M10 copy reductions.
4. **Phase D — Security**: C1 TLS for control plane; C4 SRTP/DTLS-SRTP for media; CSPRNG SSRC.
5. **Phase E — Metrics gaps** (§6) then benchmarks.

Each phase: build + run `LanScreenStreaming.Tests` (existing RTP/session/metrics suites cover much of this) + targeted new tests (payload cap, handshake timeout, seq clamp, NAL sharing).

---

## 6. Report 5 — Metrics Audit & Gaps

Existing (`StreamingMetrics` + ViewModels): capture/encode/distribution/display FPS, encode/decode ms, encoded bitrate, per-viewer queue depth/drops/AUs sent, packet loss/duplicates/reordered/incomplete-AU counters, transport errors, reconnects, CPU%, RAM, encoder identity.

Missing or misleading:
- **RTT** — Ping/Pong packets exist but heartbeat is disabled → no RTT measurement. Re-enable or measure via control-loop pong.
- **Jitter** — RTP arrival-time variance not computed (inter-arrival delta of `RtpReceiverStatistics` or per-AU timestamps).
- **True end-to-end latency** — current "Latency" is viewer pipeline ms only; capture timestamp exists in `EncodedFrame.Timestamp` but clock domains differ (capture host vs viewer host) — needs NTP-ish sync or relative measurement (e.g. RTP timestamp → playout time).
- **Per-client send FPS / bitrate** — `AccessUnitsSent` exists; add bytes/sec per viewer (`RtpMediaSender` can count UDP bytes).
- **GC metrics** — `GC.CollectionCount` deltas per second would validate H3/H4 improvements.
- **Handshake/auth failure counters** — useful once C3 lands.

Benchmark plan: use existing `PerformanceBaselineTests` + `MultiViewerLoadTests`; add allocation counters (`GC.GetAllocatedBytesForCurrentThread`) around `Packetize`/`Process` to quantify H1/H3 before/after.

---

## 7. Test Coverage Assessment

Existing suites are good: `RtpTransportTests`, `RtpMediaReceiverTests`, `RtpMediaSenderTests`, `MediaNegotiationTests`, `MultiViewerLoadTests`, `ViewerLifecycleTests`, `ProtocolAndCodecRoundTripTests`, `PerformanceBaselineTests`, `StreamingMetricsTests`.

Gaps to add:
- `PacketSerializer`: oversized `payloadLength` rejection (C2), truncated payload, bad CRC, bad magic/version.
- Handshake: client that connects and stalls → session expires (C3).
- `RtpReceiver`: far-future sequence clamp (M2), duplicate window behavior, FU-A split across loss.
- `RtpPacketizer`/shared-NAL path: identical output before/after refactor (golden test).
- Viewer scratch race: hard to unit test; cover via double-buffer API contract instead.

---

## 8. Summary

The architecture (control/media split, per-viewer senders, bounded queues, drop-oldest policies) is fundamentally sound and already reflects several prior fixes. The highest-value work is **not** redesign: it is (1) closing the unauthenticated/plaintext exposure, (2) bounding the two unbounded-input spots (payload length, handshake), (3) getting packetization off the encode thread so viewers scale, and (4) restoring viewer-liveness detection on the RTP path. Everything else is incremental CPU/GC tuning with existing tests to catch regressions.
