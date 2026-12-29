namespace TripleG3.P2P.Transfer;

internal sealed class PeerTransferV2ReceiveBudgetExhaustedException() : InvalidOperationException("The session receive budget is exhausted.");

// Reserve worst-case credit capacity before advertising it. A reservation outlives its queue
// when a completed transfer still has consumer-owned leases.
internal sealed class PeerTransferV2ReceiveBudget
{
    private readonly object gate = new();
    private readonly long maximumBytes;
    private long reservedBytes;

    internal PeerTransferV2ReceiveBudget(long maximumBytes)
    {
        if (maximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        this.maximumBytes = maximumBytes;
    }

    internal long ReservedBytes { get { lock (gate) return reservedBytes; } }

    internal Reservation Reserve(int credits, int maximumFrameBytes)
    {
        if (credits is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(credits));
        if (maximumFrameBytes is < 1 or > 16 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maximumFrameBytes));
        long bytes = (long)credits * maximumFrameBytes;
        lock (gate)
        {
            if (bytes > maximumBytes - reservedBytes) throw new PeerTransferV2ReceiveBudgetExhaustedException();
            reservedBytes += bytes;
        }
        return new Reservation(this, bytes);
    }

    private void Release(long bytes)
    {
        lock (gate) reservedBytes -= bytes;
    }

    internal sealed class Reservation(PeerTransferV2ReceiveBudget owner, long bytes) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Release(bytes);
        }
    }
}
