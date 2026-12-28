using System.Threading.Channels;

namespace TripleG3.P2P.Transfer;

// Internal ownership/credit primitive only. It neither serializes credit on the wire nor authenticates
// a peer. One credit permits one nonempty frame of at most MaximumFrameBytes. Offers must be capped
// to a session-wide memory budget before constructing queues. Enqueue must be called in wire order.
internal sealed class PeerTransferV2CreditReceiveQueue : IDisposable
{
    private readonly object gate = new();
    private readonly Channel<Lease> queue = Channel.CreateUnbounded<Lease>(new UnboundedChannelOptions
    {
        SingleReader = false,
        SingleWriter = false,
        AllowSynchronousContinuations = false
    });
    private readonly int maximumFrameBytes;
    private readonly HashSet<Lease> outstanding = [];
    private int availableCredits;
    private int returnableCredits;
    private bool completed;
    private bool disposed;
    private Exception? failure;

    internal PeerTransferV2CreditReceiveQueue(int negotiatedCredits, int maximumFrameBytes)
    {
        if (negotiatedCredits is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(negotiatedCredits));
        if (maximumFrameBytes is < 1 or > 16 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maximumFrameBytes));
        availableCredits = negotiatedCredits;
        this.maximumFrameBytes = maximumFrameBytes;
    }

    // Initial credits are advertised once by the handshake/open protocol, not via TakeReturnedCredits.
    // Exhaustion is a protocol error, not a wait on an untrusted sender.
    internal void Enqueue(ReadOnlyMemory<byte> frame)
    {
        lock (gate)
        {
            ThrowIfUnavailable();
            if (frame.IsEmpty || frame.Length > maximumFrameBytes || availableCredits == 0)
            {
                var error = new InvalidDataException("Invalid frame or receive credit exceeded.");
                AbortLocked(error);
                throw error;
            }
            Lease lease = new(this, frame.ToArray());
            outstanding.Add(lease);
            availableCredits--;
            if (!queue.Writer.TryWrite(lease)) throw new InvalidOperationException("The receive queue unexpectedly closed.");
        }
    }

    // Reading transfers ownership, but does not return credit. The caller must dispose the lease only
    // after it has stopped using its buffer. A saved ReadOnlyMemory cannot be revoked by disposal;
    // retaining it after lease release violates the contract and defeats the library memory bound.
    internal async ValueTask<Lease?> ReadAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (disposed) throw new ObjectDisposedException(nameof(PeerTransferV2CreditReceiveQueue));
                if (failure is not null) throw new InvalidDataException("The receive queue failed.", failure);
                if (queue.Reader.TryRead(out Lease? lease)) return lease;
                if (completed) return null;
            }
            await queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // The caller serializes credit with subsequent inbound dispatch: once taken, credits count as
    // advertised. An uncertain/cancelled credit write requires closing the connection; never retry.
    // The caller must stop taking/issuing credits before sending or processing terminal frames.
    internal int TakeReturnedCredits()
    {
        lock (gate)
        {
            ThrowIfUnavailable();
            int credits = returnableCredits;
            returnableCredits = 0;
            availableCredits += credits;
            return credits;
        }
    }

    internal void Complete()
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(PeerTransferV2CreditReceiveQueue));
            if (failure is not null) throw new InvalidDataException("The receive queue failed.", failure);
            if (completed) return;
            completed = true;
            returnableCredits = 0;
            queue.Writer.TryComplete();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            AbortLocked(new ObjectDisposedException(nameof(PeerTransferV2CreditReceiveQueue)));
        }
    }

    private void Release(Lease lease)
    {
        lock (gate)
        {
            if (!lease.TryRelease()) return;
            outstanding.Remove(lease);
            if (!disposed && failure is null && !completed) returnableCredits++;
        }
    }

    private void ThrowIfUnavailable()
    {
        if (disposed) throw new ObjectDisposedException(nameof(PeerTransferV2CreditReceiveQueue));
        if (failure is not null) throw new InvalidDataException("The receive queue failed.", failure);
        if (completed) throw new InvalidOperationException("The receive queue is complete.");
    }

    private void AbortLocked(Exception error)
    {
        failure = error;
        completed = true;
        returnableCredits = 0;
        while (queue.Reader.TryRead(out _)) { }
        foreach (Lease lease in outstanding) lease.TryRelease();
        outstanding.Clear();
        queue.Writer.TryComplete();
    }

    internal sealed class Lease : IDisposable
    {
        private readonly PeerTransferV2CreditReceiveQueue owner;
        private byte[]? buffer;

        internal Lease(PeerTransferV2CreditReceiveQueue owner, byte[] buffer)
        {
            this.owner = owner;
            this.buffer = buffer;
        }

        internal ReadOnlyMemory<byte> Memory => Volatile.Read(ref buffer) ?? throw new ObjectDisposedException(nameof(Lease));
        internal bool TryRelease() => Interlocked.Exchange(ref buffer, null) is not null;
        public void Dispose() => owner.Release(this);
    }
}
