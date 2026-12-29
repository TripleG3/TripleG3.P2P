using System.Threading.Channels;

namespace TripleG3.P2P.Transfer;

// Internal ownership/credit primitive only. It neither serializes credit on the wire nor authenticates
// a peer. One credit permits one nonempty frame of at most MaximumFrameBytes. Queues for the same
// session must share a budget. Enqueue must be called in wire order.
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
    private readonly PeerTransferV2ReceiveBudget.Reservation reservation;
    private readonly bool retainBudgetUntilDispose;
    private readonly HashSet<Lease> outstanding = [];
    private TaskCompletionSource<bool> creditChanged = NewSignal();
    private int availableCredits;
    private int returnableCredits;
    private bool completed;
    private bool inputComplete;
    private bool disposed;
    private Exception? failure;

    internal PeerTransferV2CreditReceiveQueue(PeerTransferV2ReceiveBudget budget, int negotiatedCredits, int maximumFrameBytes, bool retainBudgetUntilDispose = false)
    {
        ArgumentNullException.ThrowIfNull(budget);
        reservation = budget.Reserve(negotiatedCredits, maximumFrameBytes);
        this.retainBudgetUntilDispose = retainBudgetUntilDispose;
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
            if (inputComplete || frame.IsEmpty || frame.Length > maximumFrameBytes || availableCredits == 0)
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

    // Data already in flight when the receiver settles a cancellation/failure still consumes an
    // advertised credit. It is validated and discarded without returning that credit to the peer.
    internal void DiscardInFlight(ReadOnlyMemory<byte> frame)
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(PeerTransferV2CreditReceiveQueue));
            if (failure is not null) throw new InvalidDataException("The receive queue failed.", failure);
            if (!completed) throw new InvalidOperationException("The receiver has not selected a terminal outcome.");
            if (frame.IsEmpty || frame.Length > maximumFrameBytes || availableCredits == 0)
            {
                var error = new InvalidDataException("Invalid in-flight frame or receive credit exceeded.");
                AbortLocked(error);
                throw error;
            }
            availableCredits--;
        }
    }

    // Reading transfers ownership, but does not return credit. The caller must dispose the lease only
    // after it has stopped using its buffer, even after queue teardown. A saved ReadOnlyMemory
    // cannot be revoked by disposal; retaining it after release defeats the library memory bound.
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
                if (completed || inputComplete) return null;
            }
            await queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Notification is advisory: another caller can take the credits before this waiter resumes.
    // Cancellation does not change credit state. Completion, failure, and disposal wake waiters.
    internal async Task WaitForReturnedCreditsAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task signal;
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfUnavailable();
                if (returnableCredits > 0) return;
                signal = creditChanged.Task;
            }
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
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
            if (credits != 0) creditChanged = NewSignal();
            return credits;
        }
    }

    // Finishing the input stream still permits the consumer to release buffers and return credit
    // until the receiver selects its terminal outcome.
    internal void CompleteInput()
    {
        lock (gate)
        {
            ThrowIfUnavailable();
            inputComplete = true;
            queue.Writer.TryComplete();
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
            creditChanged.TrySetResult(true);
            queue.Writer.TryComplete();
            ReleaseBudgetIfFinished();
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
            if (!disposed && failure is null && !completed)
            {
                returnableCredits++;
                creditChanged.TrySetResult(true);
            }
            ReleaseBudgetIfFinished();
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
        creditChanged.TrySetResult(true);
        while (queue.Reader.TryRead(out Lease? lease))
        {
            lease.TryRelease();
            outstanding.Remove(lease);
        }
        queue.Writer.TryComplete();
        ReleaseBudgetIfFinished();
    }

    private void ReleaseBudgetIfFinished()
    {
        if (completed && outstanding.Count == 0 && (!retainBudgetUntilDispose || disposed)) reservation.Dispose();
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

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
