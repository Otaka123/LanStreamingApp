using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using LanScreenStreaming.Core.Diagnostics;
using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Protocol;
using LanScreenStreaming.Core.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Multi-viewer and slow-viewer validation (Phase 1, P1-11; Sections 4.9 / 5.2).
/// <para>
/// These are loopback, single-machine integration tests. They exercise the real
/// fan-out path — <see cref="SessionManager.BroadcastToAllAsync"/> driving one
/// <see cref="RtpMediaSender"/> per viewer and one <see cref="RtpMediaReceiver"/>
/// per viewer over real UDP sockets — and record the observed throughput and
/// per-viewer statistics. Per Rule 16 they do <b>not</b> claim any capacity: real
/// LAN numbers require the target machines.
/// </para>
/// <para>
/// The viewer side of the handshake is not exercised here (that is covered by
/// <see cref="ViewerLifecycleTests"/>); sessions are attached directly to the
/// session manager so the fan-out and isolation behaviour can be measured without
/// a full protocol round trip. Each viewer's TCP socket is bound to a distinct
/// loopback source address (127.0.0.x) so the per-IP rate limit does not reject
/// the tenth viewer.
/// </para>
/// </summary>
public class MultiViewerLoadTests
{
    private readonly ITestOutputHelper _output;

    public MultiViewerLoadTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>Access units broadcast per run.</summary>
    private const int FrameCount = 60;

    /// <summary>Payload bytes of each synthetic keyframe NAL (~7 RTP packets).</summary>
    private const int NalPayloadBytes = 8000;

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    public async Task MultiViewer_Broadcast_ReachesEveryViewer(int viewerCount)
    {
        var metrics = new StreamingMetrics();
        var sessionManager = new SessionManager(NullLogger<SessionManager>.Instance, NullLoggerFactory.Instance, metrics)
        {
            TransportMode = TransportMode.Rtp,
            MaxClients = 20
        };

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serverPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var viewers = new List<Viewer>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            for (var i = 0; i < viewerCount; i++)
            {
                viewers.Add(await AttachViewerAsync(
                    sessionManager, listener, serverPort, i, drain: true, metrics, cts.Token));
            }

            Assert.Equal(viewerCount, sessionManager.ActiveSessionCount);

            // Let every receive loop come up before the first access unit.
            await Task.Delay(200, cts.Token);

            var stopwatch = Stopwatch.StartNew();
            for (var frame = 0; frame < FrameCount; frame++)
            {
                await sessionManager.BroadcastToAllAsync(BuildAccessUnit(frame), cts.Token);
                await Task.Delay(4, cts.Token);
            }
            stopwatch.Stop();

            await WaitForAsync(
                () => viewers.All(v => v.Received >= FrameCount),
                TimeSpan.FromSeconds(10));

            var minimum = (int)(FrameCount * 0.9);
            foreach (var viewer in viewers)
            {
                Assert.True(viewer.Received >= minimum,
                    $"Viewer {viewer.Index} received {viewer.Received}/{FrameCount} access units");
            }

            var perSecond = FrameCount / stopwatch.Elapsed.TotalSeconds;
            _output.WriteLine(
                $"viewers={viewerCount} frames={FrameCount} elapsed={stopwatch.ElapsedMilliseconds}ms " +
                $"({perSecond:N1} AU/s) distribution={metrics.DistributionFps.Total} " +
                $"senderDrops={metrics.SenderDroppedAccessUnits}");

            foreach (var viewer in viewers)
            {
                _output.WriteLine(
                    $"  viewer {viewer.Index}: received={viewer.Received} " +
                    $"receiverCompleted={viewer.Receiver?.Statistics.CompletedAccessUnits ?? 0} " +
                    $"lost={viewer.Receiver?.Statistics.Lost ?? 0} " +
                    $"sent={viewer.Session.MediaStatistics.AccessUnitsSent} " +
                    $"queue={viewer.Session.MediaStatistics.QueueDepth} " +
                    $"drops={viewer.Session.MediaStatistics.DroppedAccessUnits}");
            }
        }
        finally
        {
            await TearDownAsync(viewers, sessionManager, listener);
        }
    }

    [Fact]
    public async Task SlowViewer_DoesNotStallThePipeline_OrDegradeOtherViewers()
    {
        // One viewer never reads its media socket (a throttled/stalled viewer);
        // the rest drain normally. The producer must stay prompt and the healthy
        // viewers must keep receiving their frames.
        const int healthyViewers = 4;

        var metrics = new StreamingMetrics();
        var sessionManager = new SessionManager(NullLogger<SessionManager>.Instance, NullLoggerFactory.Instance, metrics)
        {
            TransportMode = TransportMode.Rtp,
            MaxClients = 20
        };

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serverPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var viewers = new List<Viewer>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            var slow = await AttachViewerAsync(
                sessionManager, listener, serverPort, 0, drain: false, metrics, cts.Token);
            viewers.Add(slow);

            for (var i = 1; i <= healthyViewers; i++)
            {
                viewers.Add(await AttachViewerAsync(
                    sessionManager, listener, serverPort, i, drain: true, metrics, cts.Token));
            }

            Assert.Equal(healthyViewers + 1, sessionManager.ActiveSessionCount);
            await Task.Delay(200, cts.Token);

            var total = Stopwatch.StartNew();
            var slowestCallMs = 0.0;
            for (var frame = 0; frame < FrameCount; frame++)
            {
                var call = Stopwatch.StartNew();
                await sessionManager.BroadcastToAllAsync(BuildAccessUnit(frame), cts.Token);
                call.Stop();
                slowestCallMs = Math.Max(slowestCallMs, call.Elapsed.TotalMilliseconds);
                await Task.Delay(3, cts.Token);
            }
            total.Stop();

            var healthy = viewers.Where(v => v.Index != 0).ToList();
            await WaitForAsync(
                () => healthy.All(v => v.Received >= FrameCount),
                TimeSpan.FromSeconds(10));

            // The producer hand-off must never block on a stalled viewer.
            Assert.True(slowestCallMs < 200,
                $"Broadcast was stalled for {slowestCallMs:N1} ms by the throttled viewer");

            var minimum = (int)(FrameCount * 0.9);
            foreach (var viewer in healthy)
            {
                Assert.True(viewer.Received >= minimum,
                    $"Healthy viewer {viewer.Index} received {viewer.Received}/{FrameCount}");
            }

            // The stalled viewer must not have torn its session down or errored.
            Assert.Equal(ConnectionState.Streaming, slow.Session.ConnectionState);

            _output.WriteLine(
                $"throttled viewer isolation: frames={FrameCount} viewers={healthyViewers + 1} " +
                $"elapsed={total.ElapsedMilliseconds}ms slowestBroadcastCall={slowestCallMs:N2}ms " +
                $"sentBroadcasts={FrameCount} senderDrops={metrics.SenderDroppedAccessUnits}");
            _output.WriteLine(
                $"  throttled viewer: received={slow.Received} " +
                $"sent={slow.Session.MediaStatistics.AccessUnitsSent} " +
                $"queue={slow.Session.MediaStatistics.QueueDepth} " +
                $"drops={slow.Session.MediaStatistics.DroppedAccessUnits}");

            foreach (var viewer in healthy)
            {
                _output.WriteLine(
                    $"  healthy viewer {viewer.Index}: received={viewer.Received} " +
                    $"sent={viewer.Session.MediaStatistics.AccessUnitsSent} " +
                    $"queue={viewer.Session.MediaStatistics.QueueDepth} " +
                    $"drops={viewer.Session.MediaStatistics.DroppedAccessUnits}");
            }
        }
        finally
        {
            await TearDownAsync(viewers, sessionManager, listener);
        }
    }

    /// <summary>
    /// Attaches a fabricated viewer to the session manager: a TCP control socket
    /// bound to a distinct loopback source address, an RTP media socket, and a
    /// real <see cref="RtpMediaSender"/> on the server side. When
    /// <paramref name="drain"/> is true a real <see cref="RtpMediaReceiver"/>
    /// reassembles the stream (a healthy viewer); otherwise nothing reads the
    /// media socket (a stalled viewer).
    /// </summary>
    private static async Task<Viewer> AttachViewerAsync(
        SessionManager sessionManager,
        TcpListener listener,
        int serverPort,
        int index,
        bool drain,
        StreamingMetrics metrics,
        CancellationToken cancellationToken)
    {
        var sourceIp = IPAddress.Parse($"127.0.0.{index + 2}");

        var control = new TcpClient();
        control.Client.Bind(new IPEndPoint(sourceIp, 0));
        await control.ConnectAsync(IPAddress.Loopback, serverPort, cancellationToken);

        var accepted = await listener.AcceptTcpClientAsync(cancellationToken);
        var session = await sessionManager.CreateSessionAsync(accepted);
        session.SetState(ConnectionState.Handshaking, "load-test attach");

        var media = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var mediaPort = ((IPEndPoint)media.Client.LocalEndPoint!).Port;
        var ssrc = (uint)(0x5100_0000 + index);

        var viewer = new Viewer(index, control, accepted, session, media);

        if (drain)
        {
            var receiver = new RtpMediaReceiver(media, NullLogger.Instance, ssrc, metrics: metrics);
            receiver.AccessUnitReceived += _ => viewer.Count();
            await receiver.StartAsync(cancellationToken);
            viewer.Receiver = receiver;
        }

        session.MediaSsrc = ssrc;
        session.ViewerUdpPort = mediaPort;
        session.SetMediaSender(new RtpMediaSender(
            IPAddress.Loopback, mediaPort, ssrc, NullLogger.Instance, metrics: metrics));
        session.SetState(ConnectionState.Streaming, "load-test streaming");

        return viewer;
    }

    private static async Task TearDownAsync(
        List<Viewer> viewers, SessionManager sessionManager, TcpListener listener)
    {
        foreach (var viewer in viewers)
        {
            await viewer.DisposeAsync();
        }

        sessionManager.Dispose();
        listener.Stop();

        foreach (var viewer in viewers)
        {
            viewer.Control.Dispose();
            viewer.Accepted.Dispose();
        }
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Condition not met within {timeout.TotalSeconds:N0}s");
    }

    /// <summary>Builds a synthetic single-NAL keyframe access unit.</summary>
    private static EncodedFrame BuildAccessUnit(int frameNumber)
    {
        var nal = new byte[1 + NalPayloadBytes];
        nal[0] = 0x65; // IDR slice
        for (var i = 0; i < NalPayloadBytes; i++)
        {
            nal[i + 1] = (byte)((i + frameNumber) & 0xFF);
        }

        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x00, 0x00, 0x00, 0x01 });
        ms.Write(nal);

        return new EncodedFrame
        {
            Data = ms.ToArray(),
            IsKeyframe = true,
            Timestamp = frameNumber * 333_333L, // ~30 fps in 100 ns ticks
            FrameNumber = frameNumber
        };
    }

    private sealed class Viewer : IAsyncDisposable
    {
        private long _received;

        public Viewer(int index, TcpClient control, TcpClient accepted, ClientSession session, UdpClient media)
        {
            Index = index;
            Control = control;
            Accepted = accepted;
            Session = session;
            Media = media;
        }

        public int Index { get; }
        public TcpClient Control { get; }
        public TcpClient Accepted { get; }
        public ClientSession Session { get; }
        public UdpClient Media { get; }
        public RtpMediaReceiver? Receiver { get; set; }

        public long Received => Interlocked.Read(ref _received);

        public void Count() => Interlocked.Increment(ref _received);

        public async ValueTask DisposeAsync()
        {
            if (Receiver is not null)
            {
                await Receiver.DisposeAsync();
            }

            Media.Dispose();
        }
    }
}
