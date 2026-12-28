using System.Collections.Concurrent;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class PeerTransferV2StateTests
{
    private static (PeerTransferV2State A, PeerTransferV2State B) Pair(int aCapacity = 4, int bCapacity = 4, int window = 4)
    {
        Guid session = Guid.NewGuid();
        PeerTransferV2Offer a = new(2, Guid.NewGuid(), aCapacity, window);
        PeerTransferV2Offer b = new(2, Guid.NewGuid(), bCapacity, window);
        return (PeerTransferV2State.Create(session, PeerTransferV2Origin.Initiator, a, b),
            PeerTransferV2State.Create(session, PeerTransferV2Origin.Acceptor, a, b));
    }

    private static PeerTransferV2Id Open(PeerTransferV2State origin, PeerTransferV2State peer)
    {
        Assert.True(origin.TryReserveLocal(out PeerTransferV2Id id));
        Assert.True(peer.ReceiveOpen(id));
        return id;
    }

    private static void Finish(PeerTransferV2State origin, PeerTransferV2State peer, PeerTransferV2Id id)
    {
        origin.MarkTerminal(id);
        peer.MarkTerminal(id);
        Assert.True(origin.PrepareFence(id));
        origin.FenceWritten(id);
        peer.ReceiveFence(id);
        Assert.True(peer.PrepareAcknowledgement(id));
        peer.AcknowledgementWritten(id);
        origin.ReceiveAcknowledgement(id);
    }

    [Fact]
    public void Negotiation_rejects_invalid_offers_and_connection_nonces_derive_distinct_epochs()
    {
        Guid session = Guid.NewGuid();
        PeerTransferV2Offer a = new(2, Guid.NewGuid(), 4, 4);
        PeerTransferV2Offer b = new(2, Guid.NewGuid(), 4, 4);
        var state = PeerTransferV2State.Create(session, PeerTransferV2Origin.Initiator, a, b);
        Assert.Equal(state.Epoch, PeerTransferV2State.Create(session, PeerTransferV2Origin.Acceptor, a, b).Epoch);
        Assert.NotEqual(state.Epoch, PeerTransferV2State.Create(session, PeerTransferV2Origin.Initiator, a, b with { Nonce = Guid.NewGuid() }).Epoch);
        foreach (PeerTransferV2Offer invalid in new[] { b with { Version = 1 }, b with { Version = 3 }, b with { Nonce = Guid.Empty }, b with { Nonce = a.Nonce }, b with { MaximumActiveTransfers = 0 }, b with { SequenceWindow = 1025 } })
            Assert.Throws<InvalidDataException>(() => PeerTransferV2State.Create(session, PeerTransferV2Origin.Initiator, a, invalid));
    }

    [Fact]
    public void Sequential_reuse_retains_no_history_and_rejects_replays()
    {
        var (a, b) = Pair(1, 1, 1);
        for (int i = 0; i < 100; i++)
        {
            PeerTransferV2Id id = Open(a, b);
            Finish(a, b, id);
            Assert.Equal(0, a.TrackedCount);
            Assert.Equal(0, b.TrackedCount);
            Assert.Throws<InvalidDataException>(() => b.ReceiveOpen(id));
            Assert.Throws<InvalidDataException>(() => b.ReceiveFence(id));
            Assert.Throws<InvalidDataException>(() => a.ReceiveAcknowledgement(id));
        }
    }

    [Fact]
    public void Window_blocks_unbounded_reordering_until_oldest_retirement()
    {
        var (a, b) = Pair(4, 4, 3);
        PeerTransferV2Id first = Open(a, b);
        PeerTransferV2Id second = Open(a, b);
        PeerTransferV2Id third = Open(a, b);
        Finish(a, b, third);
        Finish(a, b, second);
        Assert.False(a.TryReserveLocal(out _));
        Assert.Equal(3, a.TrackedCount);
        Finish(a, b, first);
        Assert.Equal(0, a.TrackedCount);
        Finish(a, b, Open(a, b));
    }

    [Fact]
    public void Simultaneous_admission_never_exceeds_combined_local_limit()
    {
        var (a, b) = Pair(1, 1, 8);
        Assert.True(a.TryReserveLocal(out var aId));
        Assert.True(b.TryReserveLocal(out var bId));
        Assert.False(a.ReceiveOpen(bId));
        Assert.False(b.ReceiveOpen(aId));
        Assert.Equal(1, a.ActiveCount);
        Assert.Equal(1, b.ActiveCount);
        a.ReceiveOpenRejection(aId);
        b.ReceiveOpenRejection(bId);
        Assert.Equal(0, a.TrackedCount);
        Assert.Equal(0, b.TrackedCount);
        Finish(a, b, Open(a, b));
        Finish(b, a, Open(b, a));
    }

    [Fact]
    public void Concurrent_local_reservations_are_atomic()
    {
        var (a, _) = Pair(4, 4, 64);
        ConcurrentBag<PeerTransferV2Id> ids = [];
        Parallel.For(0, 1000, _ => { if (a.TryReserveLocal(out var id)) ids.Add(id); });
        Assert.Equal(4, ids.Count);
        Assert.Equal(4, ids.Distinct().Count());
        Assert.Equal(4, a.ActiveCount);
    }

    [Fact]
    public void Fence_waits_for_both_sides_writes_and_handles_fast_acknowledgement()
    {
        var (a, b) = Pair(1, 1, 1);
        var id = Open(a, b);
        IDisposable first = a.AcquireWrite(id);
        IDisposable second = b.AcquireWrite(id);
        a.MarkTerminal(id);
        b.MarkTerminal(id);
        Assert.False(a.PrepareFence(id));
        Assert.Throws<InvalidOperationException>(() => a.AcquireWrite(id));
        first.Dispose(); first.Dispose();
        Assert.True(a.PrepareFence(id));
        b.ReceiveFence(id);
        Assert.Throws<InvalidDataException>(() => b.ValidateInboundFrame(id));
        a.ValidateInboundFrame(id);
        Assert.False(b.PrepareAcknowledgement(id));
        Assert.Throws<InvalidOperationException>(() => b.AcquireWrite(id));
        second.Dispose();
        Assert.True(b.PrepareAcknowledgement(id));
        b.AcknowledgementWritten(id);
        a.ReceiveAcknowledgement(id);
        Assert.Equal(1, a.ActiveCount);
        Assert.Throws<InvalidDataException>(() => a.ValidateInboundFrame(id));
        a.FenceWritten(id);
        Assert.Equal(0, a.ActiveCount);
        Assert.Throws<InvalidDataException>(() => a.FenceWritten(id));
    }

    [Fact]
    public void Concurrent_write_admission_and_fence_have_a_single_boundary()
    {
        for (int i = 0; i < 100; i++)
        {
            var (a, b) = Pair(1, 1, 1);
            var id = Open(a, b);
            a.MarkTerminal(id);
            b.MarkTerminal(id);
            IDisposable? lease = null;
            bool fenced = false;
            Parallel.Invoke(
                () => { try { lease = a.AcquireWrite(id); } catch (InvalidOperationException) { } },
                () => fenced = a.PrepareFence(id));
            if (lease is not null)
            {
                Assert.False(fenced);
                lease.Dispose();
                Assert.True(a.PrepareFence(id));
            }
            else Assert.True(fenced);
            a.FenceWritten(id);
            b.ReceiveFence(id);
            Assert.True(b.PrepareAcknowledgement(id));
            b.AcknowledgementWritten(id);
            a.ReceiveAcknowledgement(id);
            Assert.Equal(0, a.ActiveCount);
        }
    }

    [Fact]
    public void Hostile_invalid_frames_and_illegal_transitions_fail_closed()
    {
        var (a, b) = Pair();
        var id = Open(a, b);
        Assert.Throws<InvalidDataException>(() => b.ReceiveOpen(id));
        Assert.Throws<InvalidDataException>(() => b.ReceiveOpen(id with { Sequence = 3 }));
        Assert.Throws<InvalidDataException>(() => b.ReceiveOpen(id with { Epoch = Guid.NewGuid(), Sequence = 2 }));
        Assert.Throws<InvalidDataException>(() => b.ReceiveOpen(id with { Origin = PeerTransferV2Origin.Acceptor, Sequence = 2 }));
        Assert.Throws<InvalidDataException>(() => b.ReceiveFence(id));
        Assert.Throws<InvalidDataException>(() => a.ReceiveAcknowledgement(id));
        b.MarkTerminal(id);
        Assert.Throws<InvalidDataException>(() => b.MarkTerminal(id));
        Assert.Throws<InvalidDataException>(() => a.ReceiveOpenRejection(id with { Origin = PeerTransferV2Origin.Acceptor }));
        a.MarkTerminal(id);
        Assert.True(a.PrepareFence(id));
        a.FenceWritten(id);
        b.ReceiveFence(id);
        Assert.Throws<InvalidDataException>(() => b.ReceiveFence(id));
        Assert.True(b.PrepareAcknowledgement(id));
        b.AcknowledgementWritten(id);
        a.ReceiveAcknowledgement(id);
        Assert.Throws<InvalidDataException>(() => a.AcquireWrite(id));
    }

    [Fact]
    public void Rejected_open_consumes_sequence_and_cannot_be_replayed()
    {
        var (a, b) = Pair(2, 1, 2);
        var held = Open(b, a);
        Assert.True(a.TryReserveLocal(out var rejected));
        Assert.False(b.ReceiveOpen(rejected));
        a.ReceiveOpenRejection(rejected);
        Assert.Throws<InvalidDataException>(() => b.ReceiveOpen(rejected));
        Assert.Throws<InvalidDataException>(() => a.ReceiveOpenRejection(rejected));
        Finish(b, a, held);
        Finish(a, b, Open(a, b));
    }

    [Fact]
    public void Teardown_invalidates_state_and_outstanding_leases_are_safe()
    {
        var (a, b) = Pair();
        var id = Open(a, b);
        var lease = a.AcquireWrite(id);
        a.Close(); a.Close();
        lease.Dispose(); lease.Dispose();
        Assert.Equal(0, a.TrackedCount);
        Assert.Throws<InvalidOperationException>(() => a.TryReserveLocal(out _));
        Assert.Throws<InvalidOperationException>(() => a.MarkTerminal(id));
        var (newA, newB) = Pair();
        Assert.Throws<InvalidDataException>(() => newB.ReceiveOpen(id));
        Finish(newA, newB, Open(newA, newB));
    }
}
