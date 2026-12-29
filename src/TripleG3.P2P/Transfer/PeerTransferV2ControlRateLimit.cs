namespace TripleG3.P2P.Transfer;

// Single-reader fixed-window limiter. A window starts on its first message; a monotonic clock is required.
internal sealed class PeerTransferV2ControlRateLimit(int maximum, long windowMilliseconds)
{
    private long start;
    private int count;

    internal bool TryConsume(long now)
    {
        if (count == 0 || now - start >= windowMilliseconds)
        {
            start = now;
            count = 1;
            return true;
        }
        if (count >= maximum) return false;
        count++;
        return true;
    }
}
