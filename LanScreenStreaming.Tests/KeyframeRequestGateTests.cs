using LanScreenStreaming.Core.Media;
using Xunit;

namespace LanScreenStreaming.Tests;

public class KeyframeRequestGateTests
{
    [Fact]
    public void FirstRequest_IsGranted()
    {
        var gate = new KeyframeRequestGate(400);

        Assert.True(gate.TryAcquire());
    }

    [Fact]
    public void BurstWithinInterval_IsCollapsedToOne()
    {
        var gate = new KeyframeRequestGate(10_000);

        Assert.True(gate.TryAcquire());
        Assert.False(gate.TryAcquire());
        Assert.False(gate.TryAcquire());
    }

    [Fact]
    public void RequestAfterInterval_IsGrantedAgain()
    {
        var gate = new KeyframeRequestGate(0);

        Assert.True(gate.TryAcquire());
        Assert.True(gate.TryAcquire());
    }
}
