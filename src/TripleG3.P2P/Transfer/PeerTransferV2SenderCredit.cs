using System.Buffers.Binary;

namespace TripleG3.P2P.Transfer;

// Unwired per-transfer accounting. Credit payload: big-endian UInt64 update sequence (starting at
// 1) followed by big-endian UInt32 returned frames. The dispatcher must authenticate TLS and call
// ApplyCredit in wire order. Protocol failure requires
// terminating the whole session. Credit is spendable only after an outstanding send is committed.
internal sealed class PeerTransferV2SenderCredit
{
    internal const int CreditPayloadBytes = 12;
    private readonly object gate = new();
    private readonly int maximumCredits;
    private readonly PeerTransferV2Id transferId;
    private TaskCompletionSource<bool> changed = NewSignal();
    private int available;
    private int reserved;
    private int inFlight;
    private ulong lastUpdate;
    private bool closed;
    private bool failed;

    internal PeerTransferV2SenderCredit(PeerTransferV2Id transferId, int negotiatedCredits)
    {
        if (transferId.Epoch == Guid.Empty || transferId.Sequence == 0 || transferId.Origin is not (PeerTransferV2Origin.Initiator or PeerTransferV2Origin.Acceptor))
            throw new ArgumentException("A valid transfer identity is required.", nameof(transferId));
        if (negotiatedCredits is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(negotiatedCredits));
        this.transferId = transferId;
        maximumCredits = available = negotiatedCredits;
    }

    // Reservation is refundable only before any attempt to write. Commit immediately before the
    // first byte may be written; a write error or cancellation after Commit requires session close.
    internal async ValueTask<Reservation> ReserveAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task signal;
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureOpen();
                if (available > 0)
                {
                    available--;
                    reserved++;
                    if (available == 0) changed = NewSignal();
                    return new Reservation(this);
                }
                signal = changed.Task;
            }
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal void ApplyCredit(PeerTransferV2Frame frame)
    {
        lock (gate)
        {
            EnsureOpen();
            ReadOnlySpan<byte> payload = frame.Payload.Span;
            if (frame.Kind != PeerTransferV2FrameKind.Credit || frame.Id != transferId || payload.Length != CreditPayloadBytes)
            {
                Fail();
                throw new InvalidDataException("Invalid v2 credit payload length.");
            }
            ulong sequence = BinaryPrimitives.ReadUInt64BigEndian(payload[..8]);
            uint count = BinaryPrimitives.ReadUInt32BigEndian(payload[8..]);
            if (lastUpdate == ulong.MaxValue || sequence != lastUpdate + 1 || count == 0 || count > inFlight || count > maximumCredits - available - reserved)
            {
                Fail();
                throw new InvalidDataException("Invalid, repeated, reordered, or excessive v2 credit.");
            }
            lastUpdate = sequence;
            inFlight -= (int)count;
            available += (int)count;
            changed.TrySetResult(true);
        }
    }

    internal void Close()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            changed.TrySetResult(true);
        }
    }

    private void Commit(Reservation reservation)
    {
        lock (gate)
        {
            EnsureOpen();
            if (reservation.State != 0) throw new InvalidOperationException("Credit reservation is no longer pending.");
            reservation.State = 1;
            reserved--;
            inFlight++;
        }
    }

    private void Release(Reservation reservation)
    {
        lock (gate)
        {
            if (reservation.State != 0) return;
            reservation.State = 2;
            reserved--;
            if (!closed && !failed)
            {
                available++;
                changed.TrySetResult(true);
            }
        }
    }

    private void EnsureOpen()
    {
        if (failed) throw new InvalidDataException("The v2 sender credit state has failed.");
        if (closed) throw new InvalidOperationException("The v2 sender credit state is closed.");
    }

    private void Fail()
    {
        failed = true;
        changed.TrySetResult(true);
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal sealed class Reservation(PeerTransferV2SenderCredit owner) : IDisposable
    {
        // State is read and mutated only under the owner's lock.
        internal int State;
        internal void Commit() => owner.Commit(this);
        public void Dispose() => owner.Release(this);
    }
}
