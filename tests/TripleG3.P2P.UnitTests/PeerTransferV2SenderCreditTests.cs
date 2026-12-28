using System.Buffers.Binary;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class PeerTransferV2SenderCreditTests
{
    private static readonly PeerTransferV2Id Id = new(Guid.NewGuid(), PeerTransferV2Origin.Initiator, 1);

    private static PeerTransferV2Frame Credit(ulong sequence, uint count)
    {
        byte[] payload = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(payload, sequence);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), count);
        return new(PeerTransferV2FrameKind.Credit, Id, payload);
    }

    [Fact]
    public async Task Exhausted_credit_blocks_until_valid_return_then_reuses_capacity()
    {
        var state = new PeerTransferV2SenderCredit(Id, 1);
        using var first = await state.ReserveAsync();
        first.Commit();
        Task<PeerTransferV2SenderCredit.Reservation> waiting = state.ReserveAsync().AsTask();
        Assert.False(waiting.IsCompleted);
        state.ApplyCredit(Credit(1, 1));
        using var second = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        second.Commit();
        state.ApplyCredit(Credit(2, 1));
        using var third = await state.ReserveAsync();
    }

    [Fact]
    public async Task Cancelled_wait_does_not_consume_or_release_credit()
    {
        var state = new PeerTransferV2SenderCredit(Id, 1);
        using var held = await state.ReserveAsync();
        using CancellationTokenSource cancel = new();
        Task<PeerTransferV2SenderCredit.Reservation> waiting = state.ReserveAsync(cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await state.ReserveAsync(cancelled.Token));
        Task<PeerTransferV2SenderCredit.Reservation> survivor = state.ReserveAsync().AsTask();
        Assert.False(survivor.IsCompleted);
        held.Dispose();
        using var next = await survivor.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Reserved_credit_is_not_returnable_and_abandonment_is_idempotent()
    {
        var state = new PeerTransferV2SenderCredit(Id, 1);
        var reservation = await state.ReserveAsync();
        Assert.Throws<InvalidDataException>(() => state.ApplyCredit(Credit(1, 1)));
        reservation.Dispose(); reservation.Dispose();
        await Assert.ThrowsAsync<InvalidDataException>(async () => await state.ReserveAsync());
        var healthy = new PeerTransferV2SenderCredit(Id, 1);
        var abandoned = await healthy.ReserveAsync();
        abandoned.Dispose(); abandoned.Dispose();
        using var next = await healthy.ReserveAsync();
        Assert.Throws<InvalidOperationException>(() => abandoned.Commit());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 2)]
    [InlineData(1, uint.MaxValue)]
    public async Task Invalid_first_credit_fails_closed_and_wakes_waiters(ulong sequence, uint count)
    {
        var state = new PeerTransferV2SenderCredit(Id, 1);
        using var sent = await state.ReserveAsync();
        sent.Commit();
        Task<PeerTransferV2SenderCredit.Reservation> waiting = state.ReserveAsync().AsTask();
        Assert.Throws<InvalidDataException>(() => state.ApplyCredit(Credit(sequence, count)));
        await Assert.ThrowsAsync<InvalidDataException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Throws<InvalidDataException>(() => state.ApplyCredit(Credit(1, 1)));
    }

    [Fact]
    public async Task Duplicate_and_reordered_credits_are_rejected_even_after_another_send()
    {
        foreach (ulong invalidSequence in new ulong[] { 1, 3 })
        {
            var state = new PeerTransferV2SenderCredit(Id, 1);
            using var first = await state.ReserveAsync(); first.Commit();
            state.ApplyCredit(Credit(1, 1));
            using var second = await state.ReserveAsync(); second.Commit();
            Assert.Throws<InvalidDataException>(() => state.ApplyCredit(Credit(invalidSequence, 1)));
        }
    }

    [Fact]
    public async Task Foreign_transfer_or_frame_kind_fails_credit_state()
    {
        foreach (var frame in new[]
        {
            Credit(1, 1) with { Id = Id with { Sequence = 2 } },
            Credit(1, 1) with { Id = Id with { Epoch = Guid.NewGuid() } },
            Credit(1, 1) with { Kind = PeerTransferV2FrameKind.Data }
        })
        {
            var state = new PeerTransferV2SenderCredit(Id, 1);
            using var held = await state.ReserveAsync();
            held.Commit();
            Assert.Throws<InvalidDataException>(() => state.ApplyCredit(frame));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await state.ReserveAsync());
        }
    }

    [Fact]
    public async Task Malformed_payload_and_close_wake_blocked_senders()
    {
        var state = new PeerTransferV2SenderCredit(Id, 1);
        using var held = await state.ReserveAsync();
        Task<PeerTransferV2SenderCredit.Reservation> first = state.ReserveAsync().AsTask();
        Assert.Throws<InvalidDataException>(() => state.ApplyCredit(new(PeerTransferV2FrameKind.Credit, Id, new byte[11])));
        await Assert.ThrowsAsync<InvalidDataException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        var closed = new PeerTransferV2SenderCredit(Id, 1);
        using var heldClosed = await closed.ReserveAsync();
        Task<PeerTransferV2SenderCredit.Reservation>[] waiters = Enumerable.Range(0, 8).Select(_ => closed.ReserveAsync().AsTask()).ToArray();
        closed.Close(); closed.Close();
        foreach (var waiter in waiters) await Assert.ThrowsAsync<InvalidOperationException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Throws<InvalidOperationException>(() => heldClosed.Commit());
        heldClosed.Dispose();
        Assert.Throws<InvalidOperationException>(() => closed.ApplyCredit(Credit(1, 1)));
    }

    [Fact]
    public async Task Concurrent_reservations_and_returns_never_exceed_negotiated_capacity()
    {
        const int limit = 8;
        var state = new PeerTransferV2SenderCredit(Id, limit);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        var reservations = new System.Collections.Concurrent.ConcurrentBag<PeerTransferV2SenderCredit.Reservation>();
        Task[] first = Enumerable.Range(0, limit).Select(async _ => reservations.Add(await state.ReserveAsync(deadline.Token))).ToArray();
        await Task.WhenAll(first);
        Task<PeerTransferV2SenderCredit.Reservation> blocked = state.ReserveAsync(deadline.Token).AsTask();
        Assert.False(blocked.IsCompleted);
        Parallel.ForEach(reservations, r => r.Commit());
        state.ApplyCredit(Credit(1, limit));
        using var released = await blocked.WaitAsync(deadline.Token);
        Assert.Equal(limit, reservations.Count);
    }

    [Fact]
    public async Task Concurrent_credit_commit_close_and_cancellation_fail_closed()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        for (int i = 0; i < 200; i++)
        {
            var state = new PeerTransferV2SenderCredit(Id, 1);
            var reservation = await state.ReserveAsync();
            using CancellationTokenSource cancel = new();
            Task<PeerTransferV2SenderCredit.Reservation> waiter = state.ReserveAsync(cancel.Token).AsTask();
            Parallel.Invoke(() => { try { reservation.Commit(); } catch (InvalidOperationException) { } }, state.Close, cancel.Cancel);
            Exception? error = await Record.ExceptionAsync(() => waiter.WaitAsync(deadline.Token));
            Assert.True(error is OperationCanceledException or InvalidOperationException);
            reservation.Dispose();
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await state.ReserveAsync());
        }
    }

    [Fact]
    public async Task Release_and_wait_registration_race_has_no_lost_wakeups()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        for (int i = 0; i < 300; i++)
        {
            var state = new PeerTransferV2SenderCredit(Id, 1);
            var reservation = await state.ReserveAsync();
            using ManualResetEventSlim start = new(false);
            Task<PeerTransferV2SenderCredit.Reservation> waiting = Task.Run(async () => { start.Wait(deadline.Token); return await state.ReserveAsync(deadline.Token); }, deadline.Token);
            Task release = Task.Run(() => { start.Wait(deadline.Token); reservation.Dispose(); }, deadline.Token);
            start.Set();
            using var acquired = await waiting.WaitAsync(deadline.Token);
            await release.WaitAsync(deadline.Token);
            state.Close();
        }
    }
}
