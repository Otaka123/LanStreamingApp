
# LanScreenStreaming

### Real-Time Screen Broadcasting Over Local Networks

A Windows desktop application designed to broadcast a computer screen to multiple devices over a Local Area Network (LAN), without relying on cloud services or external streaming platforms.

Built with **C#, .NET 10, and WPF**, the application implements a real-time video streaming pipeline using Windows Graphics Capture, H.264 encoding through Media Foundation, and RTP/UDP transport.

The architecture separates control communication from video delivery, with a focus on low-latency transmission, efficient frame processing, and reliable multi-client streaming.

---

## Application Preview

<p align="center">
  <img src="docs/screenshots/1.png" width="49%" alt="LanScreenStreaming Screenshot 1"/>
  <img src="docs/screenshots/2.png" width="49%" alt="LanScreenStreaming Screenshot 2"/>
</p>

<p align="center">
  <img src="docs/screenshots/3.png" width="49%" alt="LanScreenStreaming Screenshot 3"/>
  <img src="docs/screenshots/4.png" width="49%" alt="LanScreenStreaming Screenshot 4"/>
</p>

---

## Key Features

- **Real-Time Screen Broadcasting:** Capture and stream desktop content to multiple connected viewers simultaneously.
- **H.264 Video Encoding:** Hardware/media encoding support through Windows Media Foundation.
- **Low-Latency Streaming:** Per-viewer frame queues prioritize the latest frames and discard stale frames to prevent latency accumulation.
- **RTP/UDP Transport:** Efficient video delivery using RTP packetization based on RFC 6184.
- **Separate Communication Channels:** TCP for connection management and control messages, and UDP for real-time video transmission.
- **Packet Loss Recovery:** Keyframe requests and receiver-side packet reordering help restore video continuity.
- **Multi-Client Support:** Manage multiple simultaneous viewer connections with configurable connection limits.
- **Connection Management:** Automatic viewer reconnection with exponential backoff.
- **Access Control:** Optional PIN authentication and per-IP connection rate limiting.
- **Application Logging:** Built-in logging interface with persistent log files for monitoring and troubleshooting.

---

## System Architecture

The application follows a separated communication architecture consisting of two primary channels:

- **Control Plane (TCP):** Handles client connections, handshakes, optional PIN authentication, and stream configuration.
- **Media Plane (RTP/UDP):** Handles real-time H.264 video transmission between the broadcaster and connected viewers.

### Streaming Pipeline

```text
                  BROADCASTER
                       |
                       v
             Windows Graphics Capture
                       |
                       v
              Frame Processing
                       |
                       v
             H.264 Video Encoding
              (Media Foundation)
                       |
                       v
                 Stream Server
                       |
             +---------+---------+
             |                   |
             v                   v
         TCP Control          RTP / UDP
         Port 9876            Video Data
             |                   |
             +---------+---------+
                       |
             +---------+---------+
             |                   |
             v                   v
          VIEWER 1             VIEWER 2
             |                   |
             v                   v
        Packet Reordering   Packet Reordering
             |                   |
             v                   v
        H.264 Decoding      H.264 Decoding
             |                   |
             v                   v
        Video Rendering     Video Rendering
```

### Communication Protocol

| Channel | Protocol | Responsibility |
|---|---|---|
| Control | TCP | Connection establishment, authentication, and stream configuration |
| Video | RTP over UDP | Real-time H.264 video delivery |
| Recovery | TCP Control | Keyframe requests following packet loss |

Video frames are packetized according to RFC 6184, supporting Single NAL Unit and FU-A fragmentation.

The receiving side implements packet reordering to handle out-of-order UDP delivery before passing reconstructed video data to the decoder.

---

## Low-Latency Design

Real-time streaming requires controlling both transmission delay and frame processing.

The application incorporates several mechanisms to reduce unnecessary latency:

- **Latest-Frame Processing:** Per-viewer queues discard outdated frames instead of allowing processing delays to accumulate.
- **UDP-Based Video Delivery:** Avoids TCP retransmission delays in the real-time media path.
- **Packet Reordering:** Handles out-of-order packet delivery on the receiving side.
- **Keyframe Recovery:** Requests a new keyframe when packet loss affects video continuity.
- **Automatic Reconnection:** Uses exponential backoff to handle temporary connection interruptions.

These mechanisms are designed to maintain responsive video delivery under varying LAN network conditions.

---

## Technology Stack

| Category | Technologies |
|---|---|
| Programming Language | C# |
| Framework | .NET 10 |
| Desktop UI | WPF |
| Screen Capture | Windows Graphics Capture |
| Video Encoding | Windows Media Foundation |
| Video Codec | H.264 / AVC |
| Video Transport | RTP / UDP |
| Control Communication | TCP Sockets |
| Protocol Standard | RFC 6184 |
| Testing | xUnit / .NET Testing |

---

## Project Structure

```text
LanStreamingApp/
│
├── LanScreenStreaming.App/
│   ├── Views/
│   ├── ViewModels/
│   └── Application Entry Point
│
├── LanScreenStreaming.Core/
│   ├── Capture/
│   ├── Encoding/
│   ├── Decoding/
│   ├── Networking/
│   ├── Protocol/
│   └── Streaming/
│
├── LanScreenStreaming.Tests/
│
├── docs/
│   └── screenshots/
│       ├── 1.png
│       ├── 2.png
│       ├── 3.png
│       └── 4.png
│
├── LanScreenStreaming.sln
└── README.md
```

---

## Getting Started

### Prerequisites

- Windows 10 / Windows 11.
- .NET 10 SDK.
- Broadcaster and viewer devices connected to the same local network.
- Windows Firewall configured to allow application communication.

### 1. Clone the Repository

```bash
git clone https://github.com/Otaka123/LanStreamingApp.git

cd LanStreamingApp
```

### 2. Build the Solution

```bash
dotnet build LanScreenStreaming.sln -c Release
```

### 3. Run the Application

Run the application from the generated Release output, or use:

```bash
dotnet run --project LanScreenStreaming.App
```

### 4. Publish a Self-Contained Build

```bash
dotnet publish LanScreenStreaming.App -c Release -r win-x64 --self-contained
```

---

## How to Use

### Broadcaster

1. Launch the application on the computer you want to share.
2. Configure an optional viewer PIN.
3. Start screen broadcasting.
4. Share the broadcaster's local IP address with the viewers.

### Viewer

1. Launch the application on another computer connected to the same LAN.
2. Enter the broadcaster's IP address.
3. Use the default control port `9876`.
4. Enter the PIN if authentication is enabled.
5. Connect to start receiving the live screen stream.

**Note:** Ensure Windows Firewall allows the application to communicate over the local network.

---

## Logging and Diagnostics

The application provides built-in logging to help monitor connections and troubleshoot streaming issues.

Log files are stored locally at:

```text
%LOCALAPPDATA%\LanScreenStreaming\logs\
```

Log files follow this naming convention:

```text
app-YYYY-MM-DD.log
```

---

## Engineering Highlights

This project explores several practical areas of systems and software engineering:

- Real-time desktop capture and video processing.
- Hardware-accelerated media encoding and decoding through Windows Media Foundation.
- Network programming using TCP and UDP sockets.
- RTP packetization and H.264 transport.
- Multi-client connection and resource management.
- Latency-aware frame buffering and packet recovery.
- Desktop application development using WPF.
- Separation of application UI, streaming logic, and networking responsibilities.

---

## Future Improvements

Potential areas for further development include:

- Advanced streaming performance monitoring and diagnostics.
- Adaptive bitrate and frame-rate control.
- Improved network congestion handling.
- Expanded multi-client scalability testing.
- Additional hardware encoder and decoder optimization.
- Enhanced transport security.

---

## Author

**Marwan Osama Ebrahim**

.NET Developer | C# | ASP.NET Core | WPF

- GitHub: [Otaka123](https://github.com/Otaka123)
- LinkedIn: [Marwan Osama Ebrahim](https://www.linkedin.com/in/marwan-osama-ebrahim/)
- Portfolio: [otaka123.github.io](https://otaka123.github.io/)

---

<p align="center">
  <b>Built with C# and .NET</b>
  <br/>
  Real-Time Streaming • Network Programming • Desktop Engineering
</p>
