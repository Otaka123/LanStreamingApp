using System.Diagnostics;
using System.Threading;
using LanScreenStreaming.Core.Diagnostics;
using Xunit;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Tests for the diagnostics store (Phase 1, P1-09): rate-meter sampling,
/// duration averaging, counter/Reset math and process sampling. Durations use
/// Stopwatch ticks (Rule 17), so the math is exercised with explicit tick values.
/// </summary>
public class StreamingMetricsTests
{
    [Fact]
    public void RateMeter_FirstSample_ReturnsZero_ThenReportsRate()
    {
        var meter = new RateMeter();

        // No elapsed window has been observed yet.
        Assert.Equal(0, meter.Sample());

        for (var i = 0; i < 10; i++)
        {
            meter.Increment();
        }

        Thread.Sleep(100);

        var rate = meter.Sample();

        // 10 events in ~0.1s ≈ 100/s; allow generous slack for scheduler jitter.
        Assert.InRange(rate, 40, 250);
        Assert.Equal(10, meter.Total);
    }

    [Fact]
    public void RateMeter_SampleWithNoNewEvents_ReturnsZero()
    {
        var meter = new RateMeter();
        meter.Increment();
        Thread.Sleep(20);
        _ = meter.Sample();

        // No new events since the previous sample → zero regardless of elapsed time.
        Assert.Equal(0, meter.Sample());
    }

    [Fact]
    public void RateMeter_Add_AccumulatesTotal()
    {
        var meter = new RateMeter();
        meter.Add(1500);
        meter.Add(500);
        Assert.Equal(2000, meter.Total);
    }

    [Fact]
    public void DurationMeter_NoSamples_AverageIsZero()
    {
        var meter = new DurationMeter();
        Assert.Equal(0, meter.Samples);
        Assert.Equal(0, meter.AverageMilliseconds);
    }

    [Fact]
    public void DurationMeter_AveragesTicksAsMilliseconds()
    {
        var meter = new DurationMeter();
        var oneMillisecond = Stopwatch.Frequency / 1000;

        for (var i = 0; i < 10; i++)
        {
            meter.Record(oneMillisecond);
        }

        Assert.Equal(10, meter.Samples);
        Assert.InRange(meter.AverageMilliseconds, 0.9, 1.1);
    }

    [Fact]
    public void StreamingMetrics_CountersIncrementAndReset()
    {
        var metrics = new StreamingMetrics();

        metrics.RecordCaptured();
        metrics.RecordCaptured();
        metrics.RecordDroppedRawFrame();
        metrics.RecordSenderDrop();
        metrics.RecordSenderDrop();
        metrics.RecordIncompleteAccessUnits(3);
        metrics.RecordPacketsLost(5);
        metrics.RecordPacketsReordered(2);
        metrics.RecordPacketsDuplicated(1);
        metrics.RecordTransportError();
        metrics.RecordReconnect();

        metrics.EncoderIdentity = "test";
        metrics.EncoderHardware = true;

        Assert.Equal(2, metrics.CaptureFps.Total);
        Assert.Equal(1, metrics.DroppedRawFrames);
        Assert.Equal(2, metrics.SenderDroppedAccessUnits);
        Assert.Equal(3, metrics.IncompleteAccessUnits);
        Assert.Equal(5, metrics.PacketsLost);
        Assert.Equal(2, metrics.PacketsReordered);
        Assert.Equal(1, metrics.PacketsDuplicated);
        Assert.Equal(1, metrics.TransportErrors);
        Assert.Equal(1, metrics.Reconnects);

        metrics.Reset();

        Assert.Equal(0, metrics.DroppedRawFrames);
        Assert.Equal(0, metrics.SenderDroppedAccessUnits);
        Assert.Equal(0, metrics.IncompleteAccessUnits);
        Assert.Equal(0, metrics.PacketsLost);
        Assert.Equal(0, metrics.PacketsReordered);
        Assert.Equal(0, metrics.PacketsDuplicated);
        Assert.Equal(0, metrics.TransportErrors);
        Assert.Equal(0, metrics.Reconnects);
        Assert.Equal("unknown", metrics.EncoderIdentity);
        Assert.False(metrics.EncoderHardware);
    }

    [Fact]
    public void StreamingMetrics_RecordEncoded_FeedsFpsDurationAndBitrate()
    {
        var metrics = new StreamingMetrics();
        var oneMillisecond = Stopwatch.Frequency / 1000;

        metrics.RecordEncoded(1000, oneMillisecond);
        metrics.RecordEncoded(2000, oneMillisecond);

        Assert.Equal(2, metrics.EncodeFps.Total);
        Assert.Equal(3000, metrics.EncodedBytesPerSecond.Total);
        Assert.InRange(metrics.EncodeDuration.AverageMilliseconds, 0.9, 1.1);
    }

    [Fact]
    public void StreamingMetrics_RecordsRttPipelineLatencyAndJitter()
    {
        var metrics = new StreamingMetrics();
        var oneMillisecond = Stopwatch.Frequency / 1000;

        metrics.RecordRoundTripTime(oneMillisecond);
        metrics.RecordRoundTripTime(oneMillisecond);
        metrics.RecordPipelineLatency(oneMillisecond * 5);
        metrics.RecordJitter(2.5);

        Assert.Equal(2, metrics.RoundTripTime.Samples);
        Assert.InRange(metrics.RoundTripTime.AverageMilliseconds, 0.9, 1.1);
        Assert.Equal(1, metrics.PipelineLatency.Samples);
        Assert.InRange(metrics.PipelineLatency.AverageMilliseconds, 4.9, 5.1);
        Assert.Equal(2.5, metrics.JitterMilliseconds);

        // GC counters are live process values, always non-negative.
        Assert.True(metrics.Gen0Collections >= 0);
        Assert.True(metrics.Gen1Collections >= 0);
        Assert.True(metrics.Gen2Collections >= 0);
    }

    [Fact]
    public void ProcessUsageSampler_ReportsPlausibleValues()
    {
        var sampler = new ProcessUsageSampler();

        Assert.True(sampler.WorkingSetBytes > 0);

        // Prime the CPU baseline, then sample a short busy window.
        _ = sampler.SampleCpuPercent();
        Thread.Sleep(20);
        var percent = sampler.SampleCpuPercent();

        Assert.InRange(percent, 0, 100);
    }
}
