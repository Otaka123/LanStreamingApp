using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Models;
using Xunit;

namespace LanScreenStreaming.Tests;

public class StreamingQualityPresetTests
{
    [Fact]
    public void Smooth_IsLowEnoughForWeakDevices()
    {
        var profile = StreamingQualityProfile.For(StreamingQualityPreset.Smooth);

        Assert.Equal(960, profile.Width);
        Assert.Equal(540, profile.Height);
        Assert.Equal(15, profile.Framerate);
        Assert.True(profile.BitrateBps <= 3_000_000);
    }

    [Fact]
    public void Balanced_IsTheLanDefault()
    {
        var profile = StreamingQualityProfile.For(StreamingQualityPreset.Balanced);

        Assert.Equal(1280, profile.Width);
        Assert.Equal(720, profile.Height);
        Assert.Equal(24, profile.Framerate);
        Assert.Equal(5_000_000, profile.BitrateBps);
    }

    [Fact]
    public void Quality_Is1080p30()
    {
        var profile = StreamingQualityProfile.For(StreamingQualityPreset.Quality);

        Assert.Equal(1920, profile.Width);
        Assert.Equal(1080, profile.Height);
        Assert.Equal(30, profile.Framerate);
        Assert.True(profile.BitrateBps >= 8_000_000);
    }

    [Fact]
    public void LanDefaults_KeepLatencyLow()
    {
        var broadcast = new BroadcastSettings();

        Assert.Equal(TransportMode.Rtp, broadcast.Transport);
        Assert.Equal(5, broadcast.MaxClients);
        Assert.Equal(StreamingQualityPreset.Balanced, broadcast.QualityPreset);
        Assert.Equal(16, Rtp.DefaultMaxBufferedPackets);
        Assert.True(Rtp.DefaultFlushIntervalMs <= 40);
        Assert.True(Rtp.DefaultFlushIntervalMs >= 20);
    }
}
