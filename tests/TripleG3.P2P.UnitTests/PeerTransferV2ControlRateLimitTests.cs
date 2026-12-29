using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class PeerTransferV2ControlRateLimitTests
{
    [Fact]
    public void Fixed_window_rejects_excess_and_resets_at_boundary()
    {
        var limiter = new PeerTransferV2ControlRateLimit(2, 1000);
        Assert.True(limiter.TryConsume(500));
        Assert.True(limiter.TryConsume(1499));
        Assert.False(limiter.TryConsume(1499));
        Assert.True(limiter.TryConsume(1500));
        Assert.True(limiter.TryConsume(1500));
        Assert.False(limiter.TryConsume(1500));
        Assert.True(limiter.TryConsume(2500));
    }
}
