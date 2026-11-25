# Requirements Document

## Introduction

The LAN Screen Streaming WPF application is a vMix-inspired desktop application built with WPF (.NET 8) for streaming screens from one PC to multiple PCs over a closed LAN with no internet access. The application operates in two separated modes: Broadcast mode (server) for capturing and streaming screens, and Receive mode (client) for displaying streamed content. The system prioritizes real-time performance, stability, self-healing connections, and a clean dark-themed user interface.

## Glossary

- **Broadcaster**: The server-mode instance that captures and streams screen content to connected receivers
- **Receiver**: The client-mode instance that connects to a broadcaster and displays the streamed screen content
- **Application**: The LAN Screen Streaming WPF desktop application
- **User**: The person operating the application in either broadcast or receive mode
- **Network_Interface**: A physical or virtual network adapter on the host machine
- **Monitor**: A display device connected to the broadcaster PC
- **Encoding_Settings**: Configuration parameters for H.264 video encoding (bitrate, framerate, resolution)
- **Connection_State**: The current status of network connectivity (disconnected, connecting, connected, error)
- **Packet**: A unit of data transmitted over the TCP connection following the custom binary protocol
- **Heartbeat**: A periodic keep-alive message exchanged between broadcaster and receiver
- **Log_Panel**: The UI component displaying application logs with filtering capabilities
- **Glass_to_Glass_Latency**: The time delay from screen capture to display on receiver, measured in milliseconds
- **PIN**: A numeric authentication code used to secure broadcaster access
- **Client_Queue**: A per-client buffer for outgoing video packets on the broadcaster

## Requirements

### Requirement 1: Application Mode Selection

**User Story:** As a user, I want to select between Broadcast and Receive modes, so that I can configure the application for my specific role in the streaming setup.

#### Acceptance Criteria

1. THE Application SHALL provide a mode selection interface with Broadcast and Receive options
2. WHEN a mode is selected, THE Application SHALL configure the user interface for the selected mode
3. THE Application SHALL display mode-specific controls and hide controls for the non-selected mode
4. THE Application SHALL persist the last selected mode in settings
5. WHEN the mode is changed, THE Application SHALL stop any active connections before switching modes

### Requirement 2: Network Interface Selection

**User Story:** As a broadcaster, I want to select which network interface to use for streaming, so that I can control which network the stream is broadcast on.

#### Acceptance Criteria

1. WHEN in Broadcast mode, THE Application SHALL enumerate all available network interfaces
2. THE Application SHALL display each network interface with its name, IP address, and status
3. THE Application SHALL allow the user to select one network interface for broadcasting
4. THE Application SHALL validate that the selected network interface is active and has a valid IPv4 address
5. WHEN a network interface is selected, THE Application SHALL bind the broadcast server to that interface's IP address

### Requirement 3: IP Address and Port Validation

**User Story:** As a user, I want the application to validate IP addresses and ports, so that I receive clear feedback when I enter invalid network configuration.

#### Acceptance Criteria

1. WHEN a user enters an IP address, THE Application SHALL validate it against IPv4 format rules
2. IF an invalid IP address is entered, THEN THE Application SHALL display a user-friendly error message
3. WHEN a user enters a port number, THE Application SHALL validate it is between 1024 and 65535
4. IF an invalid port is entered, THEN THE Application SHALL display a user-friendly error message
5. THE Application SHALL check if the specified port is available before attempting to bind
6. IF the port is already in use, THEN THE Application SHALL display an error message indicating the port is unavailable

### Requirement 4: Monitor Selection and Screen Capture

**User Story:** As a broadcaster, I want to select which monitor to capture, so that I can stream the correct screen content to receivers.

#### Acceptance Criteria

1. WHEN in Broadcast mode, THE Application SHALL enumerate all connected monitors
2. THE Application SHALL display each monitor with its resolution, refresh rate, and position
3. THE Application SHALL allow the user to select one monitor for capture
4. WHEN a monitor is selected, THE Application SHALL initialize screen capture using Windows Graphics Capture or DXGI
5. THE Application SHALL capture the selected monitor at the configured framerate with hardware acceleration

### Requirement 5: H.264 Hardware Encoding Configuration

**User Story:** As a broadcaster, I want to configure encoding settings, so that I can balance stream quality with network bandwidth and performance.

#### Acceptance Criteria

1. THE Application SHALL provide controls for bitrate, framerate, and resolution configuration
2. THE Application SHALL validate that bitrate is between 500 Kbps and 50 Mbps
3. THE Application SHALL validate that framerate is one of: 15, 24, 30, 60 fps
4. THE Application SHALL validate that resolution does not exceed the source monitor resolution
5. WHEN encoding settings are changed, THE Application SHALL apply the new settings to the hardware encoder
6. THE Application SHALL use H.264 hardware encoding with GPU acceleration when available
7. IF hardware encoding is unavailable, THEN THE Application SHALL display a warning and fall back to software encoding

### Requirement 6: Broadcast Server Initialization

**User Story:** As a broadcaster, I want to start the broadcast server, so that receivers can connect and view my screen.

#### Acceptance Criteria

1. WHEN the user clicks Start Broadcast, THE Application SHALL validate all required settings are configured
2. THE Application SHALL bind a TCP server socket to the selected network interface and port
3. THE Application SHALL begin screen capture from the selected monitor
4. THE Application SHALL initialize the H.264 encoder with the configured settings
5. THE Application SHALL transition to broadcasting state and update the UI accordingly
6. THE Application SHALL display the broadcaster IP address and port for receivers to connect to

### Requirement 7: Multi-Client Connection Management

**User Story:** As a broadcaster, I want to manage multiple connected receivers, so that I can monitor and control who is viewing my stream.

#### Acceptance Criteria

1. WHEN a receiver connects, THE Application SHALL add the client to the connected clients list
2. THE Application SHALL display each connected client with its IP address, connection time, and status
3. THE Application SHALL create a dedicated packet queue for each connected client
4. THE Application SHALL allow the broadcaster to kick individual clients
5. WHEN a client is kicked, THE Application SHALL close the client connection and remove it from the list
6. THE Application SHALL allow the broadcaster to block clients by IP address
7. WHEN a client is blocked, THE Application SHALL reject future connection attempts from that IP address

### Requirement 8: Custom Binary Protocol Implementation

**User Story:** As a developer, I want a custom binary protocol for streaming, so that the application can efficiently transmit video data with minimal overhead.

#### Acceptance Criteria

1. THE Application SHALL implement a packet framing protocol with header and payload
2. Each packet header SHALL contain packet type, sequence number, timestamp, and payload length
3. THE Application SHALL support packet types for: video frame, heartbeat, authentication, and control messages
4. THE Application SHALL serialize packets to binary format before transmission
5. THE Application SHALL deserialize received packets and validate packet integrity
6. IF a malformed packet is received, THEN THE Application SHALL log the error and discard the packet
7. THE Application SHALL maintain packet sequence numbers to detect out-of-order or missing packets

### Requirement 9: Heartbeat and Connection Monitoring

**User Story:** As a user, I want automatic connection health monitoring, so that connection problems are detected and handled without manual intervention.

#### Acceptance Criteria

1. WHILE connected, THE Application SHALL send heartbeat packets every 5 seconds
2. THE Application SHALL expect heartbeat responses within 10 seconds
3. IF no heartbeat response is received within 10 seconds, THEN THE Application SHALL mark the connection as degraded
4. IF no heartbeat response is received within 30 seconds, THEN THE Application SHALL close the connection
5. THE Application SHALL log connection state changes with timestamps
6. THE Application SHALL update the UI to reflect current connection health status

### Requirement 10: Auto-Reconnect with Exponential Backoff

**User Story:** As a receiver, I want automatic reconnection when the connection is lost, so that I don't have to manually reconnect after temporary network issues.

#### Acceptance Criteria

1. WHEN a connection is lost, THE Application SHALL automatically attempt to reconnect
2. THE Application SHALL use exponential backoff for reconnection attempts starting at 1 second
3. THE Application SHALL double the backoff delay after each failed attempt up to a maximum of 60 seconds
4. THE Application SHALL continue reconnection attempts until manually stopped by the user
5. WHEN reconnection succeeds, THE Application SHALL reset the backoff delay to 1 second
6. THE Application SHALL display the current reconnection status and countdown in the UI

### Requirement 11: Receiver Connection and Display

**User Story:** As a receiver, I want to connect to a broadcaster and display the streamed screen, so that I can view the remote screen in real-time.

#### Acceptance Criteria

1. WHEN in Receive mode, THE Application SHALL provide fields for broadcaster IP address and port
2. WHEN the user clicks Connect, THE Application SHALL validate the IP address and port
3. THE Application SHALL check network reachability to the broadcaster before attempting connection
4. IF the broadcaster is unreachable, THEN THE Application SHALL display an error message without waiting for timeout
5. THE Application SHALL establish a TCP connection to the broadcaster
6. THE Application SHALL initialize the H.264 hardware decoder
7. WHEN video packets are received, THE Application SHALL decode and display the frames
8. THE Application SHALL render decoded frames in the display area with aspect ratio preservation

### Requirement 12: Fullscreen Display Mode

**User Story:** As a receiver, I want to view the stream in fullscreen mode, so that I can maximize screen real estate for the remote screen.

#### Acceptance Criteria

1. THE Application SHALL provide a fullscreen toggle button or keyboard shortcut
2. WHEN fullscreen is activated, THE Application SHALL hide window chrome and maximize the video display
3. WHILE in fullscreen mode, THE Application SHALL display a minimal overlay with connection status and exit controls
4. WHEN the user presses Escape or clicks Exit Fullscreen, THE Application SHALL return to windowed mode
5. THE Application SHALL maintain video aspect ratio in fullscreen mode

### Requirement 13: PIN Authentication

**User Story:** As a broadcaster, I want to protect my stream with a PIN, so that only authorized receivers can connect.

#### Acceptance Criteria

1. WHERE PIN authentication is enabled, THE Application SHALL require broadcasters to configure a numeric PIN
2. THE Application SHALL validate that the PIN is 4 to 8 digits
3. WHEN a receiver connects, THE Application SHALL require the receiver to send the PIN
4. THE Application SHALL validate the received PIN against the configured PIN
5. IF the PIN is incorrect, THEN THE Application SHALL reject the connection and log the failed attempt
6. IF the PIN is correct, THEN THE Application SHALL accept the connection and begin streaming

### Requirement 14: Rate Limiting and Security

**User Story:** As a broadcaster, I want protection against connection abuse, so that malicious clients cannot overwhelm my system.

#### Acceptance Criteria

1. THE Application SHALL limit connection attempts from a single IP address to 5 per minute
2. IF the connection attempt limit is exceeded, THEN THE Application SHALL temporarily block the IP address for 5 minutes
3. THE Application SHALL validate all received packet types and lengths
4. IF an invalid packet is received, THEN THE Application SHALL log the error and close the connection
5. THE Application SHALL limit the maximum number of concurrent connections to 20 clients
6. IF the connection limit is reached, THEN THE Application SHALL reject new connections with an appropriate error message

### Requirement 15: Windows Firewall Integration

**User Story:** As a broadcaster, I want the application to work with Windows Firewall, so that I don't have to manually configure firewall rules.

#### Acceptance Criteria

1. WHEN the application starts in Broadcast mode for the first time, THE Application SHALL check for Windows Firewall rules
2. IF no firewall rule exists for the application, THEN THE Application SHALL prompt the user to add a firewall exception
3. WHERE the user grants permission, THE Application SHALL create an inbound firewall rule for the broadcast port
4. THE Application SHALL verify that the firewall rule is active before starting the broadcast server
5. IF the firewall blocks the port, THEN THE Application SHALL display a warning with instructions to manually configure the firewall

### Requirement 16: Performance Requirements - Latency

**User Story:** As a receiver, I want low-latency streaming, so that the remote screen feels responsive and real-time.

#### Acceptance Criteria

1. THE Application SHALL achieve glass-to-glass latency of 150 milliseconds or less at 1080p 30fps
2. THE Application SHALL measure and log actual latency by embedding timestamps in video packets
3. THE Application SHALL display current latency in the receiver UI
4. IF latency exceeds 200 milliseconds, THEN THE Application SHALL log a performance warning
5. THE Application SHALL minimize buffering to reduce latency while maintaining smooth playback

### Requirement 17: Performance Requirements - Framerate and Stability

**User Story:** As a user, I want smooth and stable video streaming, so that the viewing experience is not disrupted by dropped frames or stuttering.

#### Acceptance Criteria

1. THE Application SHALL sustain 30 frames per second with less than 1% dropped frames under normal network conditions
2. THE Application SHALL monitor and log the actual framerate and dropped frame count
3. THE Application SHALL display current framerate in the UI
4. IF the dropped frame rate exceeds 5%, THEN THE Application SHALL log a performance warning
5. WHILE streaming for 24 hours continuously, THE Application SHALL maintain stable memory usage without leaks

### Requirement 18: Hardware Acceleration Requirements

**User Story:** As a user, I want the application to use hardware acceleration, so that CPU usage remains low and performance is optimized.

#### Acceptance Criteria

1. THE Application SHALL use GPU hardware acceleration for screen capture when available
2. THE Application SHALL use GPU hardware acceleration for H.264 encoding on the broadcaster
3. THE Application SHALL use GPU hardware acceleration for H.264 decoding on the receiver
4. THE Application SHALL monitor and log CPU usage during streaming
5. WHILE streaming at 1080p 30fps, THE Application SHALL use less than 15% CPU on a modern quad-core processor
6. IF hardware acceleration is unavailable, THEN THE Application SHALL log a warning and fall back to software processing

### Requirement 19: Structured Logging with Serilog

**User Story:** As a user, I want comprehensive logging, so that I can troubleshoot issues and understand application behavior.

#### Acceptance Criteria

1. THE Application SHALL use Serilog for structured logging
2. THE Application SHALL log to both file and in-memory sinks
3. THE Application SHALL support log levels: Verbose, Debug, Information, Warning, Error, Fatal
4. THE Application SHALL include context in log entries: timestamp, log level, component, and message
5. THE Application SHALL rotate log files daily and retain logs for 7 days
6. THE Application SHALL never log sensitive information such as PINs or passwords

### Requirement 20: Log Panel UI with Filtering

**User Story:** As a user, I want to view and filter logs in the application, so that I can quickly find relevant information without opening log files.

#### Acceptance Criteria

1. THE Application SHALL display a log panel in the main window
2. THE Application SHALL show the most recent 500 log entries in the log panel
3. THE Application SHALL allow filtering by log level through checkboxes or dropdown
4. WHEN a filter is applied, THE Application SHALL update the log panel to show only matching entries
5. THE Application SHALL allow text search within log messages
6. THE Application SHALL provide a button to export visible logs to a file
7. THE Application SHALL auto-scroll to the latest log entry when new logs arrive

### Requirement 21: Dark Theme vMix-Style UI

**User Story:** As a user, I want a clean dark-themed interface, so that the application is comfortable to use in dimly lit environments and visually appealing.

#### Acceptance Criteria

1. THE Application SHALL use a dark color scheme with high contrast text
2. THE Application SHALL follow vMix-inspired visual design with professional styling
3. THE Application SHALL use consistent spacing, fonts, and colors throughout the interface
4. THE Application SHALL provide clear visual feedback for interactive elements (hover, focus, disabled states)
5. THE Application SHALL use icons and labels to make controls self-explanatory
6. THE Application SHALL maintain visual consistency between Broadcast and Receive modes

### Requirement 22: Settings Persistence and Configuration

**User Story:** As a user, I want my settings to be saved, so that I don't have to reconfigure the application each time I start it.

#### Acceptance Criteria

1. THE Application SHALL persist user settings to a configuration file
2. THE Application SHALL save settings for: last mode, network interface, port, encoding settings, PIN, and window position
3. WHEN the application starts, THE Application SHALL load and apply saved settings
4. THE Application SHALL provide a settings management interface to view and modify configuration
5. THE Application SHALL validate loaded settings and use defaults if settings are invalid or missing
6. THE Application SHALL provide a "Reset to Defaults" button to restore factory settings

### Requirement 23: Connection State Management

**User Story:** As a user, I want clear visibility into connection state, so that I understand whether the system is operating correctly.

#### Acceptance Criteria

1. THE Application SHALL track connection state as one of: Disconnected, Connecting, Connected, Reconnecting, Error
2. THE Application SHALL display the current connection state prominently in the UI
3. THE Application SHALL use color coding to indicate connection health (green=connected, yellow=reconnecting, red=error)
4. WHEN the connection state changes, THE Application SHALL log the state transition with timestamp and reason
5. THE Application SHALL display connection statistics: uptime, bytes sent/received, current bitrate

### Requirement 24: Graceful Error Handling and Recovery

**User Story:** As a user, I want the application to handle errors gracefully, so that temporary issues don't crash the application or require restart.

#### Acceptance Criteria

1. WHEN an error occurs, THE Application SHALL log the error with full context and stack trace
2. THE Application SHALL display user-friendly error messages in the UI without technical jargon
3. IF a non-fatal error occurs, THEN THE Application SHALL continue operation and attempt recovery
4. IF a fatal error occurs, THEN THE Application SHALL display an error dialog and offer to restart or exit
5. THE Application SHALL catch and handle exceptions in network, encoding, and decoding operations
6. THE Application SHALL provide an "Error Report" feature to export logs and diagnostics for troubleshooting

### Requirement 25: Offline Operation Requirement

**User Story:** As a user, I want the application to work without internet access, so that I can use it on isolated networks.

#### Acceptance Criteria

1. THE Application SHALL operate entirely within a closed LAN with no internet connectivity
2. THE Application SHALL not attempt to contact external servers or perform internet-based validation
3. THE Application SHALL not require internet access for installation, activation, or operation
4. THE Application SHALL use only local network communication over TCP
5. THE Application SHALL function correctly on networks with no gateway or DNS configured

### Requirement 26: MVVM Architecture Implementation

**User Story:** As a developer, I want the application to follow MVVM architecture, so that the codebase is maintainable, testable, and follows WPF best practices.

#### Acceptance Criteria

1. THE Application SHALL separate concerns into Model, View, and ViewModel layers
2. THE Application SHALL use data binding for all UI updates
3. THE Application SHALL implement INotifyPropertyChanged for ViewModels
4. THE Application SHALL use Commands for UI interactions rather than code-behind event handlers
5. THE Application SHALL keep business logic in Models and ViewModels, not in Views
6. THE Application SHALL use dependency injection for ViewModel and service instantiation

### Requirement 27: Parsing Configuration Files

**User Story:** As a developer, I want to parse configuration files, so that I can load application settings from persistent storage.

#### Acceptance Criteria

1. WHEN a valid configuration file is provided, THE Configuration_Parser SHALL parse it into a Configuration object
2. WHEN an invalid configuration file is provided, THE Configuration_Parser SHALL return a descriptive error with line and column information
3. THE Configuration_Pretty_Printer SHALL format Configuration objects back into valid configuration files
4. FOR ALL valid Configuration objects, parsing then pretty-printing then parsing SHALL produce an equivalent object (round-trip property)
5. THE Configuration_Parser SHALL validate data types and ranges during parsing
6. THE Configuration_Parser SHALL support JSON format for configuration files

### Requirement 28: Client Queue Management

**User Story:** As a broadcaster, I want efficient per-client packet queuing, so that slow receivers don't impact other connected clients.

#### Acceptance Criteria

1. WHEN a client connects, THE Application SHALL create a dedicated packet queue for that client
2. THE Application SHALL enqueue video packets to each client's queue independently
3. THE Application SHALL monitor each queue's depth and processing rate
4. IF a client's queue exceeds 100 packets, THEN THE Application SHALL begin dropping oldest packets for that client
5. IF a client's queue consistently falls behind, THEN THE Application SHALL log a warning with the client's IP address
6. WHEN a client disconnects, THE Application SHALL dispose of the client's queue and release resources

### Requirement 29: Packet Sequence Validation

**User Story:** As a receiver, I want packet sequence validation, so that I can detect and handle out-of-order or missing packets.

#### Acceptance Criteria

1. WHEN a packet is sent, THE Application SHALL assign a monotonically increasing sequence number
2. WHEN a packet is received, THE Application SHALL validate the sequence number against the expected sequence
3. IF a packet arrives out of order, THEN THE Application SHALL log a warning with the sequence numbers
4. IF packets are missing, THEN THE Application SHALL log the gap and request retransmission if the protocol supports it
5. THE Application SHALL maintain sequence number state per connection

### Requirement 30: Comprehensive Application Logging

**User Story:** As a user, I want comprehensive logging of application events, so that I can audit usage and diagnose issues.

#### Acceptance Criteria

1. WHEN the application starts, THE Application SHALL log the version, mode, and configuration
2. WHEN a client connects or disconnects, THE Application SHALL log the event with client IP and timestamp
3. WHEN encoding or decoding errors occur, THE Application SHALL log the error with context
4. WHEN performance thresholds are exceeded, THE Application SHALL log performance warnings
5. WHEN network errors occur, THE Application SHALL log the error with socket state and error code
6. THE Application SHALL log state transitions for connection, broadcasting, and receiving states
