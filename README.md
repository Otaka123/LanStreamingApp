# LanScreenStreaming

A Windows desktop app for broadcasting your screen to other PCs on the same local network (LAN) — no cloud, no account, just your network.

![C#](https://img.shields.io/badge/C%23-WPF-512BD4) ![.NET](https://img.shields.io/badge/.NET-net10.0--windows-512BD4) ![H.264](https://img.shields.io/badge/video-H.264%20%2F%20RTP--UDP-red)

Built with WPF on .NET (`net10.0-windows`). The broadcaster captures the desktop with Windows Graphics Capture, encodes it as H.264 via Media Foundation, and streams it to viewers on the LAN. Control traffic runs over TCP; video is delivered over RTP/UDP by default (with a legacy TCP transport kept as fallback).

## Features

- **Desktop broadcast** — share your screen with multiple viewers on the LAN at the same time.
- **Low-latency by design** — per-viewer queues drop stale frames instead of accumulating delay, and lost packets trigger a keyframe request so the picture recovers fast.
- **Optional PIN** for viewers, a configurable viewer limit, and per-IP rate limiting.
- **Auto-reconnect** on the viewer side with exponential backoff.
- **Built-in logs** — viewable in the app's Logs tab and written to `%LOCALAPPDATA%\LanScreenStreaming\logs\app-YYYY-MM-DD.log`.

## How It Works

```
Broadcaster                                Viewer(s)
-----------                                ---------
Windows Graphics Capture                   Media Foundation decoder
        |                                          ^
Media Foundation H.264 encoder                     |
        |                                  RTP/UDP (video)
StreamServer  ---- TCP control (9876) --->  StreamClient
              ---- RTP/UDP video -------->  (keyframe requests on loss)
```

- **Control plane (TCP, default port 9876):** handshake, optional PIN auth, stream configuration.
- **Media plane (RTP/UDP):** H.264 access units packetized per RFC 6184 (single NAL / FU-A), with a reorder buffer on the receiving side.

## Requirements

- Windows 10/11 (Windows Graphics Capture and Media Foundation are Windows APIs)
- .NET SDK matching the project's target framework (`net10.0-windows`) to build from source
- Broadcaster and viewers on the same LAN; allow the app through Windows Firewall when prompted

## Build & Run

```powershell
git clone https://github.com/Otaka123/LanStreamingApp.git
cd LanStreamingApp
dotnet build LanScreenStreaming.sln -c Release
```

Then run the app from `LanScreenStreaming.App`'s Release output, or publish a self-contained build:

```powershell
dotnet publish LanScreenStreaming.App -c Release -r win-x64 --self-contained
```

## Usage

1. On the broadcasting PC, open the app, set a PIN if you want one, and start broadcasting.
2. On each viewer PC, open the app, enter the broadcaster's IP address (port `9876` by default) and the PIN if set, and connect.
3. If a viewer can't connect, check that both PCs are on the same network and that Windows Firewall allows the app on the broadcaster.

## Project Layout

| Project | Role |
|---|---|
| `LanScreenStreaming.App` | WPF user interface (broadcast / receive / logs) |
| `LanScreenStreaming.Core` | Protocol, server/client, capture, H.264 encode/decode, RTP transport |
| `LanScreenStreaming.Tests` | Unit tests |

## License

<!-- TODO: add a license -->

## Author

**Marwan Osama Ebrahim** — [LinkedIn](https://www.linkedin.com/in/marwan-osama-ebrahim) · [Portfolio](https://otaka123.github.io)
