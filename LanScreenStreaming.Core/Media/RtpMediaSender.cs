using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using LanScreenStreaming.Core.Diagnostics;
using LanScreenStreaming.Core.Encoding;
using Microsoft.Extensions.Logging;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Media sender for the RTP/UDP path. Owns one UDP socket and a bounded outbound
/// queue per viewer so a slow viewer can never stall capture, encoding, or the
/// other viewers (migration design §9.4, §9.7).
/// <para>
/// Each access unit is packetized once (RFC 6184) into a list of RTP packets and
/// enqueued. The queue holds whole access units, so an overflow always drops a
/// complete AU rather than corrupting one; when that happens a keyframe is
/// requested so the viewer can resynchronise.
/// </para>
/// </summary>
public sealed class RtpMediaSender : IMediaSender
{
    private readonly IPEndPoint _viewerEndpoint;
    private readonly ILogger _logger;
    private readonly RtpPacketizer _packetizer;
    private readonly UdpClient _udpClient;
    private readonly Channel<EncodedFrame> _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _sendLoop;
    private readonly StreamingMetrics? _metrics;

    private long _baseTimestampTicks = -1;
    private long _sent;
    private int _drops;
    private bool _disposed;

    /// <summary>
    /// Raised when an access unit was dropped because the viewer could not keep
    /// up, so the pipeline should produce a fresh keyframe for it.
    /// </summary>
    public event Action? KeyframeRequired;

    /// <summary>Number of access units dropped due to outbound-queue overflow.</summary>
    public int Drops => Volatile.Read(ref _drops);

    /// <inheritdoc />
    public TransportMode Mode => TransportMode.Rtp;

    /// <inheritdoc />
    public MediaSenderStatistics Statistics => new(
        Interlocked.Read(ref _sent),
        _queue.Reader.Count,
        Drops);

    /// <summary>
    /// Initializes a new RTP media sender targeting one viewer.
    /// </summary>
    /// <param name="viewerAddress">Viewer IP address to send RTP to.</param>
    /// <param name="viewerUdpPort">Viewer UDP port to send RTP to.</param>
    /// <param name="ssrc">RTP synchronization source for this media stream.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="payloadType">RTP payload type (default 96).</param>
    /// <param name="maxPayloadSize">Maximum RTP payload size in bytes.</param>
    /// <param name="metrics">Optional metrics store for per-viewer diagnostics.</param>
    public RtpMediaSender(
        IPAddress viewerAddress,
        int viewerUdpPort,
        uint ssrc,
        ILogger logger,
        byte payloadType = Rtp.DefaultPayloadType,
        int maxPayloadSize = Rtp.DefaultMaxPayloadSize,
        StreamingMetrics? metrics = null)
    {
        _viewerEndpoint = new IPEndPoint(
            viewerAddress ?? throw new ArgumentNullException(nameof(viewerAddress)), viewerUdpPort);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _metrics = metrics;
        _packetizer = new RtpPacketizer(ssrc, payloadType, maxPayloadSize);

        _udpClient = new UdpClient(_viewerEndpoint.AddressFamily);
        UdpLan.Configure(_udpClient);

        // Small bounded depth keeps latency low while absorbing 60 fps send bursts.
        // "Wait" full-mode makes TryWrite report a full queue so the overflow policy
        // can drop a whole (oldest) access unit. The queue holds the shared,
        // immutable EncodedFrame; packetization happens on this sender's own
        // thread so the encode loop is never blocked by per-viewer work (audit H1).
        _queue = Channel.CreateBounded<EncodedFrame>(new BoundedChannelOptions(4)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _sendLoop = Task.Run(RunSendLoopAsync);
    }

    /// <inheritdoc />
    public Task SendAccessUnitAsync(EncodedFrame accessUnit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accessUnit);
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        // Enqueue only: packetization (Annex-B split + RTP headers + fragmentation)
        // runs on this sender's send loop, off the encode thread (audit H1).
        if (_queue.Writer.TryWrite(accessUnit))
        {
            Interlocked.Increment(ref _sent);
            return Task.CompletedTask;
        }

        // Queue full: the viewer is behind. Drop the oldest whole AU, enqueue the
        // newest, and request a keyframe so the viewer can resynchronise.
        _queue.Reader.TryRead(out _);
        _queue.Writer.TryWrite(accessUnit);
        Interlocked.Increment(ref _sent);
        Interlocked.Increment(ref _drops);
        _metrics?.RecordSenderDrop();
        _logger.LogDebug("RTP queue overflow for {Endpoint}; dropped an access unit and requested a keyframe",
            _viewerEndpoint);
        KeyframeRequired?.Invoke();

        return Task.CompletedTask;
    }

    private async Task RunSendLoopAsync()
    {
        try
        {
            await foreach (var accessUnit in _queue.Reader.ReadAllAsync(_cts.Token))
            {
                var packets = _packetizer.Packetize(accessUnit.Data, NextTimestamp(accessUnit.Timestamp));
                foreach (var packet in packets)
                {
                    try
                    {
                        await _udpClient.SendAsync(packet, packet.Length, _viewerEndpoint).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                    {
                        // Isolate the failure: stop this viewer's sender without
                        // affecting the producer or the other viewers.
                        _logger.LogWarning(ex, "RTP send to {Endpoint} failed; stopping this media sender",
                            _viewerEndpoint);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
    }

    /// <summary>
    /// Maps an access-unit capture timestamp (100 ns ticks) to a monotonic 90 kHz
    /// RTP timestamp relative to the first access unit.
    /// </summary>
    private uint NextTimestamp(long captureTicks)
    {
        if (_baseTimestampTicks < 0)
        {
            _baseTimestampTicks = captureTicks;
        }

        var delta = captureTicks - _baseTimestampTicks;
        if (delta < 0)
        {
            delta = 0;
        }

        return (uint)(delta * Rtp.ClockRate / TimeSpan.TicksPerSecond);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.Writer.TryComplete();
        _cts.Cancel();

        try
        {
            await Task.WhenAny(_sendLoop, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown races.
        }

        _udpClient.Dispose();
        _cts.Dispose();
    }
}
