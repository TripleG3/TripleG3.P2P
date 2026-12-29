using System.Security.Cryptography;

namespace TripleG3.P2P.Transfer;

// Experimental protocol machinery only. It is not registered with the session factory or wire protocol.
internal enum PeerTransferV2Origin : byte { Initiator = 1, Acceptor = 2 }

internal readonly record struct PeerTransferV2Offer(int Version, Guid Nonce, int MaximumActiveTransfers, int SequenceWindow);
internal readonly record struct PeerTransferV2Id(Guid Epoch, PeerTransferV2Origin Origin, ulong Sequence);

internal sealed class PeerTransferV2State
{
    internal const int Version = 2;
    private readonly object gate = new();
    private readonly PeerTransferV2Origin localOrigin;
    private readonly int capacity;
    private readonly int window;
    private readonly Dictionary<PeerTransferV2Id, Entry> entries = [];
    private readonly Direction local = new();
    private readonly Direction remote = new();
    private bool closed;

    private PeerTransferV2State(Guid epoch, PeerTransferV2Origin localOrigin, int capacity, int window)
    {
        Epoch = epoch;
        this.localOrigin = localOrigin;
        this.capacity = capacity;
        this.window = window;
    }

    internal Guid Epoch { get; }
    internal int ActiveCount { get { lock (gate) return entries.Count; } }
    internal int TrackedCount { get { lock (gate) return entries.Count + local.Retired.Count + remote.Retired.Count; } }

    // Offers must be exchanged and confirmed inside an authenticated, fresh transport. Nonces must be
    // generated independently for every connection; this class cannot authenticate the exchange.
    internal static PeerTransferV2State Create(Guid sessionId, PeerTransferV2Origin localOrigin, PeerTransferV2Offer initiator, PeerTransferV2Offer acceptor)
    {
        if (sessionId == Guid.Empty || localOrigin is not (PeerTransferV2Origin.Initiator or PeerTransferV2Origin.Acceptor))
            throw new ArgumentException("A session and a valid local origin are required.");
        ValidateOffer(initiator);
        ValidateOffer(acceptor);
        if (initiator.Nonce == acceptor.Nonce) throw new InvalidDataException("Peer nonces must differ.");
        Span<byte> material = stackalloc byte[48];
        sessionId.TryWriteBytes(material[..16]);
        initiator.Nonce.TryWriteBytes(material.Slice(16, 16));
        acceptor.Nonce.TryWriteBytes(material.Slice(32, 16));
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(material, hash);
        Guid epoch = new(hash[..16]);
        return new(epoch, localOrigin, localOrigin == PeerTransferV2Origin.Initiator ? initiator.MaximumActiveTransfers : acceptor.MaximumActiveTransfers,
            Math.Min(initiator.SequenceWindow, acceptor.SequenceWindow));
    }

    private static void ValidateOffer(PeerTransferV2Offer offer)
    {
        if (offer.Version != Version || offer.Nonce == Guid.Empty || offer.MaximumActiveTransfers is < 1 or > 1024 || offer.SequenceWindow is < 1 or > 1024)
            throw new InvalidDataException("Invalid or unsupported v2 offer.");
    }

    // Local opens must be serialized on the wire in reservation order. A failed or cancelled open
    // whose frame may have been written must close the connection unless it is settled explicitly.
    internal bool TryReserveLocal(out PeerTransferV2Id id)
    {
        lock (gate)
        {
            EnsureOpen();
            id = default;
            if (entries.Count >= capacity || !CanAdvance(local)) return false;
            id = new(Epoch, localOrigin, Next(local));
            entries.Add(id, new Entry());
            return true;
        }
    }

    // Call in wire order. Rejected opens consume their sequence, so replay cannot become a new open.
    internal bool ReceiveOpen(PeerTransferV2Id id)
    {
        lock (gate)
        {
            EnsureOpen();
            ValidateId(id, RemoteOrigin);
            if (!CanAdvance(remote) || id.Sequence != NextValue(remote))
                throw new InvalidDataException("Remote open is repeated, out of order, or outside the window.");
            Next(remote);
            if (entries.Count >= capacity)
            {
                Retire(remote, id.Sequence);
                return false;
            }
            entries.Add(id, new Entry());
            return true;
        }
    }

    internal void RejectInboundOpen(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id, RemoteOrigin);
            if (entry.Terminal || entry.Sealed || entry.Writes != 0 || entry.Used)
                throw new InvalidDataException("Unexpected inbound open rejection.");
            Remove(id);
        }
    }

    // A rejection is legal only before any transfer operation or terminal transition.
    internal void ReceiveOpenRejection(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id, localOrigin);
            if (entry.Terminal || entry.Sealed || entry.Writes != 0 || entry.Used)
                throw new InvalidDataException("Unexpected open rejection.");
            Remove(id);
        }
    }

    // A lease covers an admitted outbound transfer frame until its bytes have actually been written,
    // or until the connection is irrecoverably closed. Queuing alone is not completion.
    internal IDisposable AcquireWrite(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id);
            if (entry.Sealed) throw new InvalidOperationException("Transfer writes are fenced.");
            entry.Used = true;
            checked { entry.Writes++; }
            return new WriteLease(this, entry);
        }
    }

    // Invoke for every incoming transfer frame before dispatch. Until an origin receives the
    // acknowledgement it may still receive frames written before the peer observed the fence.
    internal void ValidateInboundFrame(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id);
            if (id.Origin == localOrigin ? entry.AckReceived : entry.Sealed)
                throw new InvalidDataException("Transfer frame arrived after its retirement boundary.");
        }
    }

    internal void MarkTerminal(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id);
            if (entry.Terminal) throw new InvalidDataException("Duplicate terminal transition.");
            entry.Terminal = true;
        }
    }

    // The origin seals before waiting for outstanding writes. Once true, emit the fence as the next
    // transfer frame. The caller must call FenceWritten after the write, or close on an uncertain write.
    internal bool PrepareFence(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id, localOrigin);
            if (!entry.Terminal || entry.FencePrepared) throw new InvalidOperationException("Transfer cannot be fenced.");
            entry.Sealed = true;
            if (entry.Writes != 0) return false;
            entry.FencePrepared = true;
            return true;
        }
    }

    // Wait only after sealing with PrepareFence or ReceiveFence. Cancellation abandons this
    // wait, not the seal or any write; the caller must still prepare and transmit the fence/ack.
    // A successful wait is a point-in-time notification, not permission to write after close.
    internal async Task WaitForWriteDrainAsync(PeerTransferV2Id id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<bool> drained;
        lock (gate)
        {
            Entry entry = Find(id);
            if (!entry.Sealed) throw new InvalidOperationException("Transfer writes are not fenced.");
            if (entry.Writes == 0) return;
            entry.WriteDrain ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            drained = entry.WriteDrain.Task;
        }

        if (!await drained.WaitAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The v2 state closed before writes drained.");
    }

    internal void FenceWritten(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id, localOrigin);
            if (!entry.FencePrepared || entry.FenceWritten) throw new InvalidDataException("Unexpected fence write.");
            entry.FenceWritten = true;
            if (entry.AckReceived) Remove(id);
        }
    }

    internal void ReceiveFence(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id, RemoteOrigin);
            if (!entry.Terminal || entry.Sealed) throw new InvalidDataException("Unexpected retirement fence.");
            entry.Sealed = true;
        }
    }

    // Acknowledgement must itself be written only after this returns true. Keep capacity until
    // AckWritten; on an uncertain write the transport must terminate rather than reuse capacity.
    internal bool PrepareAcknowledgement(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id, RemoteOrigin);
            if (!entry.Sealed || entry.AckPrepared) throw new InvalidOperationException("No pending fence.");
            if (entry.Writes != 0) return false;
            entry.AckPrepared = true;
            return true;
        }
    }

    internal void AcknowledgementWritten(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id, RemoteOrigin);
            if (!entry.AckPrepared) throw new InvalidDataException("Unexpected acknowledgement write.");
            Remove(id);
        }
    }

    internal void ReceiveAcknowledgement(PeerTransferV2Id id)
    {
        lock (gate)
        {
            Entry entry = Find(id, localOrigin);
            if (!entry.FencePrepared || entry.AckReceived) throw new InvalidDataException("Unexpected retirement acknowledgement.");
            entry.AckReceived = true;
            if (entry.FenceWritten) Remove(id);
        }
    }

    // Close invalidates all operations; existing leases can still be disposed safely.
    internal void Close()
    {
        lock (gate)
        {
            closed = true;
            foreach (Entry entry in entries.Values) entry.WriteDrain?.TrySetResult(false);
            entries.Clear();
            local.Retired.Clear();
            remote.Retired.Clear();
        }
    }

    private PeerTransferV2Origin RemoteOrigin => localOrigin == PeerTransferV2Origin.Initiator ? PeerTransferV2Origin.Acceptor : PeerTransferV2Origin.Initiator;
    private void EnsureOpen() { if (closed) throw new InvalidOperationException("The v2 state is closed."); }
    private void ValidateId(PeerTransferV2Id id, PeerTransferV2Origin origin)
    {
        if (id.Epoch != Epoch || id.Origin != origin || id.Sequence == 0) throw new InvalidDataException("Invalid transfer identity.");
    }
    private Entry Find(PeerTransferV2Id id, PeerTransferV2Origin? origin = null)
    {
        EnsureOpen();
        if (id.Epoch != Epoch || id.Sequence == 0 || id.Origin is not (PeerTransferV2Origin.Initiator or PeerTransferV2Origin.Acceptor) || (origin.HasValue && id.Origin != origin))
            throw new InvalidDataException("Invalid transfer identity.");
        return entries.TryGetValue(id, out Entry? entry) ? entry : throw new InvalidDataException("Unknown or retired transfer.");
    }
    private bool CanAdvance(Direction direction) => !direction.Exhausted && NextValue(direction) - direction.Watermark <= (ulong)window;
    private static ulong NextValue(Direction direction) => direction.Last + 1;
    private static ulong Next(Direction direction)
    {
        ulong next = NextValue(direction);
        direction.Last = next;
        direction.Exhausted = next == ulong.MaxValue;
        return next;
    }
    private void Remove(PeerTransferV2Id id)
    {
        entries.Remove(id);
        Retire(id.Origin == localOrigin ? local : remote, id.Sequence);
    }
    private static void Retire(Direction direction, ulong sequence)
    {
        direction.Retired.Add(sequence);
        while (direction.Watermark != ulong.MaxValue && direction.Retired.Remove(direction.Watermark + 1)) direction.Watermark++;
    }
    private void Release(Entry entry)
    {
        lock (gate)
        {
            entry.Writes--;
            if (entry.Writes == 0 && !closed) entry.WriteDrain?.TrySetResult(true);
        }
    }
    private sealed class Direction
    {
        internal ulong Last;
        internal ulong Watermark;
        internal bool Exhausted;
        internal readonly HashSet<ulong> Retired = [];
    }
    private sealed class Entry
    {
        internal int Writes;
        internal TaskCompletionSource<bool>? WriteDrain;
        internal bool Used, Terminal, Sealed, FencePrepared, FenceWritten, AckPrepared, AckReceived;
    }
    private sealed class WriteLease(PeerTransferV2State owner, Entry entry) : IDisposable
    {
        private int disposed;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Release(entry); }
    }
}
