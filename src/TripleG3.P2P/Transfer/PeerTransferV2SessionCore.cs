using System.Net.Security;
using System.Threading.Channels;

namespace TripleG3.P2P.Transfer;

// Queue-full, uncertain writes, protocol errors and cancellation after open abort the entire session.
// Approval callbacks must promptly honor cancellation; DisposeAsync drains them and can otherwise
// wait indefinitely. Hosts must not perform detached work beyond the callback's completion.
internal sealed class PeerTransferV2SessionCore : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Stream stream;
    private readonly PeerTransferV2Negotiated negotiated;
    private readonly PeerTransferV2NegotiationOptions options;
    private readonly PeerTransferV2ReceiveBudget budget;
    private readonly PeerTransferV2OutboundDispatcher outbound;
    private readonly Queue<Transfer> incoming = new();
    private TaskCompletionSource<bool> incomingChanged = NewIncomingSignal();
    private readonly Channel<ControlMessage> controls = Channel.CreateBounded<ControlMessage>(8);
    private readonly PeerTransferV2Origin localOrigin;
    private ulong sentControlSequence, receivedControlSequence;
    private readonly PeerTransferV2ControlRateLimit controlRate = new(1024, 1000);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task reader;
    private readonly Func<PeerTransferV2Id, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> approveInbound;
    private readonly HashSet<Task> maintenance = [];
    private readonly Dictionary<PeerTransferV2Id, Transfer> active = [];
    private bool closed;
    private Task? disposal;
    private Task shutdownCompletion = Task.CompletedTask;

    private PeerTransferV2SessionCore(Stream stream, PeerTransferV2Negotiated negotiated, PeerTransferV2NegotiationOptions options, bool initiator, Func<PeerTransferV2Id, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> approveInbound)
    {
        this.stream = stream; this.negotiated = negotiated; this.options = options; this.approveInbound = approveInbound;
        localOrigin = initiator ? PeerTransferV2Origin.Initiator : PeerTransferV2Origin.Acceptor;
        budget = new(options.ReceiveBudgetBytes);
        outbound = new(stream, 32, 1024 * 1024, Math.Max(8192, negotiated.RemoteFrameBytes), options.AfterFrameWrite);
        reader = ReadLoop();
    }

    internal Guid ConnectionId => negotiated.State.Epoch;
    internal int RemoteFrameBytes => negotiated.RemoteFrameBytes;
    internal int? RemoteTransferBytes => negotiated.RemoteTransferBytes;

    internal static async Task<PeerTransferV2SessionCore> CreateAsync(SslStream stream, PeerTransferV2NegotiationOptions options, bool initiator, Func<PeerTransferV2Id, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> approveInbound, CancellationToken token)
    {
        ValidateCreate(options, approveInbound);
        var result = await PeerTransferV2Negotiation.NegotiateAsync(stream, options, initiator, token).ConfigureAwait(false);
        try { return new(stream, result, options, initiator, approveInbound); }
        catch { stream.Dispose(); throw; }
    }

    internal static async Task<PeerTransferV2SessionCore> CreateAsync(TrustedPeerChannel channel, PeerTransferV2NegotiationOptions options, bool initiator, Func<PeerTransferV2Id, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> approveInbound, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ValidateCreate(options, approveInbound);
        var result = await PeerTransferV2Negotiation.NegotiateAsync(channel, options, initiator, token).ConfigureAwait(false);
        try { return new(channel.Stream, result, options, initiator, approveInbound); }
        catch { channel.Stream.Dispose(); throw; }
    }

    private static void ValidateCreate(PeerTransferV2NegotiationOptions options, Func<PeerTransferV2Id, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> approveInbound)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Session);
        ArgumentNullException.ThrowIfNull(approveInbound);
        if (options.Session.MaximumConcurrentTransfers != (options.ConcurrentTransfers ? 2 : 1)) throw new ArgumentException("Invalid prototype capacity.", nameof(options));
        if (options.ConcurrentTransfers && options.ReceiveBudgetBytes < (long)options.Session.MaximumConcurrentTransfers * options.ReceiveCredits * options.ReceiveFrameBytes)
            throw new ArgumentException("Receive budget cannot cover all concurrent transfers.", nameof(options));
        if (options.CertificateAuthorizer is null) throw new ArgumentException("Certificate-bound authorization is required.", nameof(options));
    }

    internal async Task<Transfer> OpenAsync(ReadOnlyMemory<byte> metadata, CancellationToken token)
    {
        if (metadata.IsEmpty || metadata.Length > 4096) throw new ArgumentException("Bounded nonempty metadata is required.", nameof(metadata));
        token.ThrowIfCancellationRequested();
        Transfer t;
        lock (gate)
        {
            EnsureOpen();
            FinalizeWrittenAckLocked();
            if (!negotiated.State.TryReserveLocal(out var id)) throw new InvalidOperationException("Transfer capacity unavailable.");
            try
            {
                t = new(this, id, true, metadata.ToArray()); active.Add(id, t);
                SendLocked(new(PeerTransferV2FrameKind.Open, id, t.Metadata));
            }
            catch { StopLocked(); throw; }
        }
        try { await t.opened.Task.WaitAsync(token).ConfigureAwait(false); return t; }
        catch (OperationCanceledException) { Stop(); throw; }
    }

    internal async ValueTask<Transfer> AcceptAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task signal;
            lock (gate)
            {
                EnsureOpen();
                token.ThrowIfCancellationRequested();
                if (incoming.TryDequeue(out Transfer? transfer)) return transfer;
                signal = incomingChanged.Task;
            }
            await signal.WaitAsync(token).ConfigureAwait(false);
        }
    }

    // Session controls are opaque. Cancellation is honored before admission only; after admission
    // the write cannot be retracted and completion means local stream write, not remote delivery.
    // Receive-queue overflow fails the connection rather than blocking the single frame reader.
    internal async Task SendControlAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        if (payload.IsEmpty || payload.Length > negotiated.RemoteControlBytes) throw new ArgumentException("Control payload exceeds the negotiated peer limit.", nameof(payload));
        token.ThrowIfCancellationRequested();
        Task written;
        lock (gate)
        {
            EnsureOpen();
            token.ThrowIfCancellationRequested();
            if (sentControlSequence == ulong.MaxValue) { StopLocked(); throw new InvalidOperationException("Control sequence exhausted."); }
            var id = new PeerTransferV2Id(negotiated.State.Epoch, localOrigin, ++sentControlSequence);
            written = SendLocked(new(PeerTransferV2FrameKind.SessionControl, id, payload));
        }
        await written.ConfigureAwait(false);
    }

    internal async ValueTask<ControlMessage> ReadControlAsync(CancellationToken token) =>
        await controls.Reader.ReadAsync(token).ConfigureAwait(false);

    internal sealed class ControlMessage
    {
        private readonly byte[] payload;
        internal ControlMessage(byte[] payload) => this.payload = payload;
        internal ReadOnlyMemory<byte> Payload => payload.ToArray();
    }

    private async Task ReadLoop()
    {
        await Task.Yield();
        try
        {
            while (true)
            {
                var frame = await PeerTransferV2Wire.ReadAsync(stream, Math.Max(8192, options.ReceiveFrameBytes), shutdown.Token).ConfigureAwait(false);
                // The peer can observe an acknowledgement before its local write task completes.
                // Do not advance the remote sequence window until prior acknowledgements settle.
                if (frame.Kind == PeerTransferV2FrameKind.Open)
                {
                    if (frame.Payload.IsEmpty || frame.Payload.Length > 4096) throw new InvalidDataException("Invalid transfer metadata.");
                    Task[] pending;
                    lock (gate)
                    {
                        EnsureOpen();
                        pending = active.Values.Where(t => t.ackWrite is not null && !t.ackFinalized).Select(t => t.ackWrite!).ToArray();
                    }
                    options.OpenReadObserver?.Invoke();
                    await Task.WhenAll(pending).WaitAsync(shutdown.Token).ConfigureAwait(false);
                }
                lock (gate) { EnsureOpen(); DispatchLocked(frame); }
            }
        }
        catch { Stop(); }
    }

    private void DispatchLocked(PeerTransferV2Frame frame)
    {
        if (frame.Kind == PeerTransferV2FrameKind.SessionControl)
        {
            PeerTransferV2Origin remoteOrigin = localOrigin == PeerTransferV2Origin.Initiator ? PeerTransferV2Origin.Acceptor : PeerTransferV2Origin.Initiator;
            if (frame.Id.Epoch != negotiated.State.Epoch || frame.Id.Origin != remoteOrigin || receivedControlSequence == ulong.MaxValue ||
                frame.Id.Sequence != receivedControlSequence + 1 || frame.Payload.IsEmpty || frame.Payload.Length > options.ReceiveControlBytes)
                throw new InvalidDataException("Invalid session control frame.");
            if (!controlRate.TryConsume(Environment.TickCount64)) throw new InvalidDataException("Session control rate exceeded.");
            if (!controls.Writer.TryWrite(new ControlMessage(frame.Payload.ToArray()))) throw new InvalidDataException("Session control queue overflow.");
            receivedControlSequence++;
            return;
        }
        if (frame.Kind == PeerTransferV2FrameKind.Open)
        {
            if (frame.Payload.IsEmpty || frame.Payload.Length > 4096) throw new InvalidDataException("Invalid transfer metadata.");
            FinalizeWrittenAckLocked();
            if (!negotiated.State.ReceiveOpen(frame.Id)) { SendLocked(new(PeerTransferV2FrameKind.OpenRejected, frame.Id, ReadOnlyMemory<byte>.Empty)); return; }
            Transfer t;
            try { t = new Transfer(this, frame.Id, false, frame.Payload.ToArray()); }
            catch (PeerTransferV2ReceiveBudgetExhaustedException)
            {
                negotiated.State.RejectInboundOpen(frame.Id);
                SendLocked(new(PeerTransferV2FrameKind.OpenRejected, frame.Id, ReadOnlyMemory<byte>.Empty));
                return;
            }
            active.Add(frame.Id, t);
            TrackLocked(ApproveInboundAsync(t));
            return;
        }
        if (!active.TryGetValue(frame.Id, out var transfer)) throw new InvalidDataException("Unknown transfer.");
        negotiated.State.ValidateInboundFrame(frame.Id);
        if (frame.Kind == PeerTransferV2FrameKind.OpenAccepted)
        {
            Empty(frame);
            if (!transfer.sender || !transfer.opened.TrySetResult(true)) throw new InvalidDataException("Unexpected acceptance.");
            return;
        }
        if (frame.Kind == PeerTransferV2FrameKind.OpenRejected)
        {
            Empty(frame);
            if (!transfer.sender || !transfer.opened.TrySetException(new IOException("Transfer rejected."))) throw new InvalidDataException("Unexpected rejection.");
            negotiated.State.ReceiveOpenRejection(frame.Id); transfer.credit!.Close(); active.Remove(frame.Id); return;
        }
        if (transfer.sender ? !transfer.opened.Task.IsCompletedSuccessfully : !transfer.approved)
            throw new InvalidDataException("Transfer frame arrived before open acceptance.");
        if (frame.Kind is not (PeerTransferV2FrameKind.Data or PeerTransferV2FrameKind.Credit)) Empty(frame);
        var disposition = transfer.sequence.Apply(frame.Kind, false);
        switch (frame.Kind)
        {
            case PeerTransferV2FrameKind.Data:
                if (disposition == PeerTransferV2FrameDisposition.DiscardData) transfer.receive!.DiscardInFlight(frame.Payload); else transfer.receive!.Enqueue(frame.Payload);
                break;
            case PeerTransferV2FrameKind.Credit: transfer.credit!.ApplyCredit(frame); break;
            case PeerTransferV2FrameKind.SenderCompleted: transfer.receive!.CompleteInput(); transfer.senderDone.TrySetResult(true); break;
            case PeerTransferV2FrameKind.Cancel:
            case PeerTransferV2FrameKind.Failed:
                if (!transfer.sender && transfer.sequence.Outcome == PeerTransferV2TerminalOutcome.None) OutcomeLocked(transfer, frame.Kind);
                else if (transfer.sender) FenceLocked(transfer);
                break;
            case PeerTransferV2FrameKind.TransferCompleted: FenceLocked(transfer); break;
            case PeerTransferV2FrameKind.Fence:
                negotiated.State.ReceiveFence(frame.Id);
                if (!negotiated.State.PrepareAcknowledgement(frame.Id)) throw new InvalidOperationException("Unexpected undrained write.");
                transfer.sequence.Apply(PeerTransferV2FrameKind.FenceAcknowledgement, true);
                transfer.ackWrite = SendLocked(new(PeerTransferV2FrameKind.FenceAcknowledgement, frame.Id, ReadOnlyMemory<byte>.Empty));
                TrackLocked(FinishAck(transfer, transfer.ackWrite));
                break;
            case PeerTransferV2FrameKind.FenceAcknowledgement:
                negotiated.State.ReceiveAcknowledgement(frame.Id); transfer.ackReceived = true; FinishSenderRetirementLocked(transfer); break;
            default: throw new InvalidDataException("Unexpected transfer frame.");
        }
    }

    private async Task ApproveInboundAsync(Transfer t)
    {
        await Task.Yield();
        try
        {
            bool accepted = await approveInbound(t.Id, t.Metadata.ToArray(), shutdown.Token).ConfigureAwait(false);
            lock (gate)
            {
                if (closed || !IsCurrent(t)) return;
                if (!accepted)
                {
                    negotiated.State.RejectInboundOpen(t.Id);
                    t.receive!.Dispose(); active.Remove(t.Id);
                    SendLocked(new(PeerTransferV2FrameKind.OpenRejected, t.Id, ReadOnlyMemory<byte>.Empty));
                    return;
                }
                t.approved = true;
                if (incoming.Count >= options.Session.MaximumConcurrentTransfers) throw new InvalidDataException("Inbound notification overflow.");
                incoming.Enqueue(t);
                incomingChanged.TrySetResult(true);
                incomingChanged = NewIncomingSignal();
                SendLocked(new(PeerTransferV2FrameKind.OpenAccepted, t.Id, ReadOnlyMemory<byte>.Empty));
            }
        }
        catch { Stop(); }
    }

    private void OutcomeLocked(Transfer t, PeerTransferV2FrameKind kind)
    {
        t.sequence.Apply(kind, true); t.receive!.Complete(); negotiated.State.MarkTerminal(t.Id);
        if (kind != PeerTransferV2FrameKind.TransferCompleted)
            t.senderDone.TrySetCanceled();
        SendLocked(new(kind, t.Id, ReadOnlyMemory<byte>.Empty));
    }
    private void FenceLocked(Transfer t)
    {
        t.sendStopped = true;
        negotiated.State.MarkTerminal(t.Id);
        if (!negotiated.State.PrepareFence(t.Id)) throw new InvalidOperationException("Unexpected undrained write.");
        t.sequence.Apply(PeerTransferV2FrameKind.Fence, true);
        TrackLocked(FinishFence(t, SendLocked(new(PeerTransferV2FrameKind.Fence, t.Id, ReadOnlyMemory<byte>.Empty))));
    }
    private async Task FinishFence(Transfer t, Task written)
    {
        try { await written.ConfigureAwait(false); lock (gate) { if (closed) return; negotiated.State.FenceWritten(t.Id); t.fenceWritten = true; FinishSenderRetirementLocked(t); } }
        catch { Stop(); }
    }
    private void FinishSenderRetirementLocked(Transfer t)
    {
        if (!t.fenceWritten || !t.ackReceived) return;
        active.Remove(t.Id); t.credit!.Close(); t.retired.TrySetResult(t.sequence.Outcome);
    }
    private async Task FinishAck(Transfer t, Task written)
    {
        try
        {
            await written.ConfigureAwait(false);
            lock (gate)
            {
                if (closed) return;
                FinishAckLocked(t);
            }
        }
        catch { Stop(); }
    }
    private void FinalizeWrittenAckLocked()
    {
        foreach (var retiring in active.Values.ToArray())
            if (retiring.ackWrite is { IsCompletedSuccessfully: true }) FinishAckLocked(retiring);
    }
    private void FinishAckLocked(Transfer t)
    {
        if (t.ackFinalized) return;
        negotiated.State.AcknowledgementWritten(t.Id);
        t.ackFinalized = true;
        int pendingCount = incoming.Count;
        for (int i = 0; i < pendingCount; i++)
        {
            var pending = incoming.Dequeue();
            if (!ReferenceEquals(pending, t)) incoming.Enqueue(pending);
        }
        active.Remove(t.Id); t.receive!.Dispose(); t.retired.TrySetResult(t.sequence.Outcome);
    }
    private Task SendLocked(PeerTransferV2Frame frame)
    {
        try
        {
            if (!outbound.TryEnqueue(frame, out var written)) throw new IOException("Outbound queue full.");
            TrackLocked(Observe(written)); return written;
        }
        catch { StopLocked(); throw; }
    }
    private void TrackLocked(Task task)
    {
        maintenance.Add(task);
        _ = task.ContinueWith(completed => { lock (gate) maintenance.Remove(completed); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    private async Task Observe(Task written) { try { await written.ConfigureAwait(false); } catch { Stop(); } }
    private static TaskCompletionSource<bool> NewIncomingSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Empty(PeerTransferV2Frame frame) { if (!frame.Payload.IsEmpty) throw new InvalidDataException("Invalid control payload."); }
    private void EnsureOpen() { if (closed) throw new IOException("Session closed."); }
    private bool IsCurrent(Transfer transfer) => active.TryGetValue(transfer.Id, out var current) && ReferenceEquals(current, transfer);
    private void EnsureCurrent(Transfer transfer) { EnsureOpen(); if (!IsCurrent(transfer)) throw new InvalidOperationException("Transfer is no longer active."); }
    private void Stop() { lock (gate) StopLocked(); }
    private void StopLocked()
    {
        if (closed) return;
        closed = true; negotiated.State.Close(); incoming.Clear(); incomingChanged.TrySetResult(true);
        controls.Writer.TryComplete(new IOException("Session closed."));
        while (controls.Reader.TryRead(out _)) { }
        foreach (var t in active.Values)
        {
            t.credit?.Close(); t.receive?.Dispose();
            t.opened.TrySetException(new IOException("Session closed.")); t.senderDone.TrySetException(new IOException("Session closed.")); t.retired.TrySetException(new IOException("Session closed."));
        }
        active.Clear();
        shutdownCompletion = Task.Run(() =>
        {
            try { shutdown.Cancel(); } catch { }
            try { stream.Dispose(); } catch { }
        });
    }
    public ValueTask DisposeAsync()
    {
        lock (gate) { disposal ??= DisposeCore(); return new(disposal); }
    }
    private async Task DisposeCore()
    {
        await Task.Yield();
        Stop();
        await shutdownCompletion.ConfigureAwait(false);
        await outbound.DisposeAsync().ConfigureAwait(false);
        await reader.ConfigureAwait(false);
        Task[] pending;
        lock (gate) pending = [.. maintenance];
        await Task.WhenAll(pending).ConfigureAwait(false);
        shutdown.Dispose();
    }

    internal sealed class Transfer
    {
        private readonly PeerTransferV2SessionCore owner;
        internal readonly PeerTransferV2Id Id;
        internal readonly bool sender;
        private readonly byte[] metadata;
        internal ReadOnlyMemory<byte> Metadata => metadata.ToArray();
        internal bool approved;
        internal readonly PeerTransferV2TerminalSequence sequence;
        internal readonly PeerTransferV2CreditReceiveQueue? receive;
        internal readonly PeerTransferV2SenderCredit? credit;
        internal readonly TaskCompletionSource<bool> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> senderDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<PeerTransferV2TerminalOutcome> retired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool fenceWritten, ackReceived, ackFinalized, sendStopped, endRequested;
        internal Task? ackWrite;
        private ulong creditSequence;
        internal Transfer(PeerTransferV2SessionCore owner, PeerTransferV2Id id, bool sender, byte[] metadata)
        {
            this.owner = owner; Id = id; this.sender = sender; this.metadata = metadata; sequence = new(sender);
            if (sender) credit = new(id, owner.negotiated.RemoteCredits);
            else receive = new(owner.budget, owner.options.ReceiveCredits, owner.options.ReceiveFrameBytes, true);
        }
        internal async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            if (!sender || data.IsEmpty || data.Length > owner.negotiated.RemoteFrameBytes) throw new ArgumentException("Invalid data.");
            using var permit = await credit!.ReserveAsync(token).ConfigureAwait(false);
            Task written;
            lock (owner.gate)
            {
                owner.EnsureCurrent(this);
                if (sendStopped) throw new InvalidOperationException("The sender has stopped sending data.");
                try
                {
                    sequence.Apply(PeerTransferV2FrameKind.Data, true); permit.Commit();
                    written = owner.SendLocked(new(PeerTransferV2FrameKind.Data, Id, data));
                }
                catch { owner.StopLocked(); throw; }
            }
            try { await written.ConfigureAwait(false); }
            catch (Exception error) { owner.Stop(); throw new IOException("Transfer write failed.", error); }
        }
        internal ValueTask<PeerTransferV2CreditReceiveQueue.Lease?> ReadAsync(CancellationToken token) =>
            receive is null ? throw new InvalidOperationException("Only the receiver reads data.") : receive.ReadAsync(token);
        internal void ReturnCredit() => ReturnCreditCore(false);
        internal void ReturnCreditIfActive() => ReturnCreditCore(true);
        private void ReturnCreditCore(bool ignoreTerminal)
        {
            if (sender) throw new InvalidOperationException("Only the receiver returns credit.");
            lock (owner.gate)
            {
                if (ignoreTerminal && (owner.closed || !owner.IsCurrent(this) || sequence.Outcome != PeerTransferV2TerminalOutcome.None)) return;
                owner.EnsureCurrent(this);
                int count;
                try { count = receive!.TakeReturnedCredits(); }
                catch { owner.StopLocked(); throw; }
                if (count == 0) return;
                try
                {
                    sequence.Apply(PeerTransferV2FrameKind.Credit, true);
                    owner.SendLocked(new(PeerTransferV2FrameKind.Credit, Id, PeerTransferV2Wire.EncodeCredit(checked(++creditSequence), (uint)count)));
                }
                catch { owner.StopLocked(); throw; }
            }
        }
        internal void SenderComplete()
        {
            if (!sender) throw new InvalidOperationException("Only the sender can finish sending.");
            lock (owner.gate)
            {
                owner.EnsureCurrent(this);
                if (sendStopped) throw new InvalidOperationException("The sender has stopped sending data.");
                try { sequence.Apply(PeerTransferV2FrameKind.SenderCompleted, true); sendStopped = true; owner.SendLocked(new(PeerTransferV2FrameKind.SenderCompleted, Id, ReadOnlyMemory<byte>.Empty)); }
                catch { owner.StopLocked(); throw; }
            }
        }
        internal void Complete()
        {
            if (sender) throw new InvalidOperationException("Only the receiver decides completion.");
            lock (owner.gate)
            {
                owner.EnsureCurrent(this);
                if (sequence.Outcome != PeerTransferV2TerminalOutcome.None) throw new InvalidOperationException("The transfer has already ended.");
                try { owner.OutcomeLocked(this, PeerTransferV2FrameKind.TransferCompleted); } catch { owner.StopLocked(); throw; }
            }
        }
        internal void Cancel() => End(PeerTransferV2FrameKind.Cancel);
        internal void Fail() => End(PeerTransferV2FrameKind.Failed);
        private void End(PeerTransferV2FrameKind kind)
        {
            lock (owner.gate)
            {
                owner.EnsureCurrent(this);
                if (endRequested || sequence.Outcome != PeerTransferV2TerminalOutcome.None) throw new InvalidOperationException("The transfer has already ended.");
                try
                {
                    endRequested = true;
                    if (!sender) owner.OutcomeLocked(this, kind);
                    else { sequence.Apply(kind, true); sendStopped = true; owner.SendLocked(new(kind, Id, ReadOnlyMemory<byte>.Empty)); }
                }
                catch { owner.StopLocked(); throw; }
            }
        }
        internal Task WaitSenderDoneAsync(CancellationToken token) => senderDone.Task.WaitAsync(token);
        internal Task<PeerTransferV2TerminalOutcome> WaitRetiredAsync(CancellationToken token) => retired.Task.WaitAsync(token);
    }
}
