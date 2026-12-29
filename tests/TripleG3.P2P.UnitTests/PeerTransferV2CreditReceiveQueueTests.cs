using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class PeerTransferV2CreditReceiveQueueTests
{
    private static PeerTransferV2CreditReceiveQueue CreateQueue(int credits, int frameBytes) =>
        new(new PeerTransferV2ReceiveBudget((long)Math.Max(credits, 1) * Math.Max(frameBytes, 1)), credits, frameBytes);
    [Fact]
    public async Task Credit_stays_charged_after_dequeue_until_lease_is_released_and_advertised()
    {
        using PeerTransferV2CreditReceiveQueue queue = CreateQueue(2, 4);
        byte[] source = [1, 2];
        queue.Enqueue(source);
        queue.Enqueue(new byte[] { 3 });
        source[0] = 9;
        using var first = (await queue.ReadAsync())!;
        using var second = (await queue.ReadAsync())!;
        Assert.Equal(new byte[] { 1, 2 }, first.Memory.ToArray());
        Assert.Equal(0, queue.TakeReturnedCredits());
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.Memory);
        Assert.Equal(1, queue.TakeReturnedCredits());
        Assert.Equal(0, queue.TakeReturnedCredits());
        queue.Enqueue(new byte[] { 4 });
        first.Dispose();
        Assert.Equal(0, queue.TakeReturnedCredits());
        second.Dispose();
        Assert.Equal(1, queue.TakeReturnedCredits());
        using var third = (await queue.ReadAsync())!;
        Assert.Equal(new byte[] { 4 }, third.Memory.ToArray());
    }

    [Fact]
    public async Task Exhaustion_before_lease_release_fails_closed_and_wakes_readers()
    {
        using PeerTransferV2CreditReceiveQueue queue = CreateQueue(1, 4);
        queue.Enqueue(new byte[] { 1 });
        using var held = (await queue.ReadAsync())!;
        Task<PeerTransferV2CreditReceiveQueue.Lease?> waiting = queue.ReadAsync().AsTask();
        Assert.Throws<InvalidDataException>(() => queue.Enqueue(new byte[] { 2 }));
        Assert.Equal(new byte[] { 1 }, held.Memory.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        held.Dispose();
        Assert.Throws<InvalidDataException>(() => queue.TakeReturnedCredits());
    }

    [Fact]
    public async Task Unadvertised_released_credit_cannot_authorize_a_frame()
    {
        using PeerTransferV2CreditReceiveQueue queue = CreateQueue(1, 4);
        queue.Enqueue(new byte[] { 1 });
        using var lease = (await queue.ReadAsync())!;
        lease.Dispose();
        Assert.Throws<InvalidDataException>(() => queue.Enqueue(new byte[] { 2 }));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await queue.ReadAsync());
    }

    [Fact]
    public async Task Cancellation_does_not_consume_credit_or_dequeue_buffer()
    {
        using PeerTransferV2CreditReceiveQueue queue = CreateQueue(1, 4);
        using CancellationTokenSource cancellation = new();
        Task<PeerTransferV2CreditReceiveQueue.Lease?> waiting = queue.ReadAsync(cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        queue.Enqueue(new byte[] { 6 });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await queue.ReadAsync(cancellation.Token));
        using var lease = (await queue.ReadAsync())!;
        Assert.Equal(new byte[] { 6 }, lease.Memory.ToArray());
        Assert.Equal(0, queue.TakeReturnedCredits());
    }

    [Fact]
    public async Task Complete_drains_pending_buffers_but_never_returns_further_credit()
    {
        using PeerTransferV2CreditReceiveQueue queue = CreateQueue(2, 4);
        queue.Enqueue(new byte[] { 1 });
        using var first = (await queue.ReadAsync())!;
        queue.Enqueue(new byte[] { 2 });
        queue.Complete();
        first.Dispose();
        using var second = (await queue.ReadAsync())!;
        Assert.Equal(new byte[] { 2 }, second.Memory.ToArray());
        second.Dispose();
        Assert.Null(await queue.ReadAsync());
        Assert.Throws<InvalidOperationException>(() => queue.TakeReturnedCredits());
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(new byte[] { 3 }));
    }

    [Fact]
    public async Task Teardown_wakes_waiters_and_held_leases_release_safely()
    {
        PeerTransferV2CreditReceiveQueue queue = CreateQueue(1, 4);
        queue.Enqueue(new byte[] { 1 });
        var lease = (await queue.ReadAsync())!;
        Task<PeerTransferV2CreditReceiveQueue.Lease?>[] waiters = Enumerable.Range(0, 5).Select(_ => queue.ReadAsync().AsTask()).ToArray();
        queue.Dispose();
        queue.Dispose();
        Assert.Equal(new byte[] { 1 }, lease.Memory.ToArray());
        foreach (var waiter in waiters)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
        lease.Dispose();
        lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => queue.TakeReturnedCredits());
        Assert.Throws<ObjectDisposedException>(() => lease.Memory);
    }

    [Fact]
    public async Task Duplicate_concurrent_release_returns_only_one_credit()
    {
        using PeerTransferV2CreditReceiveQueue queue = CreateQueue(1, 4);
        queue.Enqueue(new byte[] { 1 });
        var lease = (await queue.ReadAsync())!;
        Parallel.For(0, 1000, _ => lease.Dispose());
        Assert.Equal(1, queue.TakeReturnedCredits());
        Assert.Equal(0, queue.TakeReturnedCredits());
        queue.Enqueue(new byte[] { 2 });
        Assert.Throws<InvalidDataException>(() => queue.Enqueue(new byte[] { 3 }));
    }

    [Fact]
    public async Task Concurrent_releases_and_credit_collection_never_duplicate_credit()
    {
        const int count = 256;
        using PeerTransferV2CreditReceiveQueue queue = CreateQueue(count, 4);
        for (int i = 0; i < count; i++) queue.Enqueue(new byte[] { 1 });
        var leases = new PeerTransferV2CreditReceiveQueue.Lease[count];
        for (int i = 0; i < count; i++) leases[i] = (await queue.ReadAsync())!;
        int returned = 0;
        Parallel.Invoke(
            () => Parallel.ForEach(leases, lease => { lease.Dispose(); lease.Dispose(); }),
            () => { for (int i = 0; i < count; i++) Interlocked.Add(ref returned, queue.TakeReturnedCredits()); });
        returned += queue.TakeReturnedCredits();
        Assert.Equal(count, returned);
        for (int i = 0; i < count; i++) queue.Enqueue(new byte[] { 1 });
        Assert.Throws<InvalidDataException>(() => queue.Enqueue(new byte[] { 1 }));
    }

    [Fact]
    public async Task Release_racing_teardown_never_reopens_credit()
    {
        for (int i = 0; i < 200; i++)
        {
            PeerTransferV2CreditReceiveQueue queue = CreateQueue(1, 4);
            queue.Enqueue(new byte[] { 1 });
            var lease = (await queue.ReadAsync())!;
            Parallel.Invoke(lease.Dispose, queue.Dispose);
            Assert.Throws<ObjectDisposedException>(() => lease.Memory);
            Assert.Throws<ObjectDisposedException>(() => queue.TakeReturnedCredits());
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Credit_notification_has_no_lost_wakeup_and_cancellation_is_independent()
    {
        using var queue = CreateQueue(1, 4);
        queue.Enqueue(new byte[] { 1 });
        using var lease = (await queue.ReadAsync())!;
        using CancellationTokenSource cancel = new();
        Task cancelled = queue.WaitForReturnedCreditsAsync(cancel.Token);
        Task survivor = queue.WaitForReturnedCreditsAsync();
        Assert.False(survivor.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(0, queue.TakeReturnedCredits());
        lease.Dispose();
        await survivor.WaitAsync(TimeSpan.FromSeconds(5));
        await queue.WaitForReturnedCreditsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, queue.TakeReturnedCredits());
        Task next = queue.WaitForReturnedCreditsAsync();
        Assert.False(next.IsCompleted);
        queue.Enqueue(new byte[] { 2 });
        using var nextLease = (await queue.ReadAsync())!;
        nextLease.Dispose();
        await next.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Credit_waiters_wake_on_complete_failure_and_disposal()
    {
        using var complete = CreateQueue(1, 4);
        Task completed = complete.WaitForReturnedCreditsAsync();
        complete.Complete();
        await Assert.ThrowsAsync<InvalidOperationException>(() => completed.WaitAsync(TimeSpan.FromSeconds(5)));
        using var failed = CreateQueue(1, 4);
        Task failWait = failed.WaitForReturnedCreditsAsync();
        Assert.Throws<InvalidDataException>(() => failed.Enqueue(ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<InvalidDataException>(() => failWait.WaitAsync(TimeSpan.FromSeconds(5)));
        var disposed = CreateQueue(1, 4);
        Task disposeWait = disposed.WaitForReturnedCreditsAsync();
        disposed.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposeWait.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Budget_reserves_advertised_capacity_and_holds_through_lease_release_after_close()
    {
        var budget = new PeerTransferV2ReceiveBudget(12);
        var first = new PeerTransferV2CreditReceiveQueue(budget, 2, 4);
        var second = new PeerTransferV2CreditReceiveQueue(budget, 1, 4);
        Assert.Equal(12, budget.ReservedBytes);
        Assert.Throws<PeerTransferV2ReceiveBudgetExhaustedException>(() => new PeerTransferV2CreditReceiveQueue(budget, 1, 1));
        first.Enqueue(new byte[] { 1 });
        var lease = (await first.ReadAsync())!;
        first.Dispose();
        Assert.Equal(12, budget.ReservedBytes);
        Assert.Equal(new byte[] { 1 }, lease.Memory.ToArray());
        lease.Dispose();
        lease.Dispose();
        Assert.Equal(4, budget.ReservedBytes);
        using var replacement = new PeerTransferV2CreditReceiveQueue(budget, 2, 4);
        Assert.Equal(12, budget.ReservedBytes);
        second.Dispose();
        replacement.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task Completion_and_overflow_hold_budget_until_dequeued_leases_are_released()
    {
        var budget = new PeerTransferV2ReceiveBudget(8);
        using var completed = new PeerTransferV2CreditReceiveQueue(budget, 1, 4);
        using var failed = new PeerTransferV2CreditReceiveQueue(budget, 1, 4);
        completed.Enqueue(new byte[] { 1 });
        var retained = (await completed.ReadAsync())!;
        completed.Complete();
        failed.Enqueue(new byte[] { 2 });
        Assert.Throws<InvalidDataException>(() => failed.Enqueue(new byte[] { 3 }));
        Assert.Equal(4, budget.ReservedBytes);
        Assert.Throws<PeerTransferV2ReceiveBudgetExhaustedException>(() => new PeerTransferV2CreditReceiveQueue(budget, 2, 4));
        retained.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void Concurrent_budget_reservations_are_atomic_and_overflow_safe()
    {
        var budget = new PeerTransferV2ReceiveBudget(32);
        var queues = new System.Collections.Concurrent.ConcurrentBag<PeerTransferV2CreditReceiveQueue>();
        Parallel.For(0, 100, _ =>
        {
            try { queues.Add(new PeerTransferV2CreditReceiveQueue(budget, 1, 4)); }
            catch (InvalidOperationException) { }
        });
        Assert.Equal(8, queues.Count);
        Assert.Equal(32, budget.ReservedBytes);
        Parallel.ForEach(queues, queue => { queue.Dispose(); queue.Dispose(); });
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PeerTransferV2ReceiveBudget(0));
        var tiny = new PeerTransferV2ReceiveBudget(1);
        Assert.Throws<PeerTransferV2ReceiveBudgetExhaustedException>(() => new PeerTransferV2CreditReceiveQueue(tiny, 1024, 16 * 1024 * 1024));
        Assert.Equal(0, tiny.ReservedBytes);
    }

    [Fact]
    public async Task Release_racing_notification_registration_never_loses_wakeup()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        for (int i = 0; i < 300; i++)
        {
            var budget = new PeerTransferV2ReceiveBudget(4);
            var queue = new PeerTransferV2CreditReceiveQueue(budget, 1, 4);
            queue.Enqueue(new byte[] { 1 });
            var lease = (await queue.ReadAsync())!;
            using ManualResetEventSlim start = new(false);
            Task waiting = Task.Run(async () => { start.Wait(deadline.Token); await queue.WaitForReturnedCreditsAsync(deadline.Token); }, deadline.Token);
            Task release = Task.Run(() => { start.Wait(deadline.Token); lease.Dispose(); }, deadline.Token);
            start.Set();
            await Task.WhenAll(waiting, release).WaitAsync(deadline.Token);
            queue.Dispose();
            Assert.Equal(0, budget.ReservedBytes);
        }
    }

    [Fact]
    public async Task Credit_wait_cancellation_and_close_race_wakes_without_credit_leak()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        for (int i = 0; i < 200; i++)
        {
            var budget = new PeerTransferV2ReceiveBudget(4);
            var queue = new PeerTransferV2CreditReceiveQueue(budget, 1, 4);
            queue.Enqueue(new byte[] { 1 });
            var lease = (await queue.ReadAsync())!;
            using CancellationTokenSource cancelled = new();
            Task waiting = queue.WaitForReturnedCreditsAsync(cancelled.Token);
            Task observer = queue.WaitForReturnedCreditsAsync();
            Parallel.Invoke(cancelled.Cancel, queue.Dispose, lease.Dispose);
            Exception? error = await Record.ExceptionAsync(() => waiting.WaitAsync(deadline.Token));
            Assert.True(error is null or OperationCanceledException or ObjectDisposedException);
            Exception? observed = await Record.ExceptionAsync(() => observer.WaitAsync(deadline.Token));
            Assert.True(observed is null or ObjectDisposedException);
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Throws<ObjectDisposedException>(() => queue.TakeReturnedCredits());
        }
    }

    [Fact]
    public void Discarded_crossing_frames_consume_credit_and_keep_budget_until_retirement()
    {
        var budget = new PeerTransferV2ReceiveBudget(8);
        using var queue = new PeerTransferV2CreditReceiveQueue(budget, 2, 4, retainBudgetUntilDispose: true);
        Assert.Throws<InvalidOperationException>(() => queue.DiscardInFlight(new byte[] { 1 }));
        queue.Complete();
        Assert.Equal(8, budget.ReservedBytes);
        queue.DiscardInFlight(new byte[] { 1 });
        queue.DiscardInFlight(new byte[] { 2 });
        Assert.Throws<InvalidDataException>(() => queue.DiscardInFlight(new byte[] { 3 }));
        Assert.Equal(8, budget.ReservedBytes);
        queue.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task Malformed_frames_and_invalid_limits_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateQueue(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateQueue(1025, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateQueue(1, 0));
        using PeerTransferV2CreditReceiveQueue empty = CreateQueue(1, 4);
        Assert.Throws<InvalidDataException>(() => empty.Enqueue(ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await empty.ReadAsync());
        using PeerTransferV2CreditReceiveQueue oversized = CreateQueue(1, 4);
        Assert.Throws<InvalidDataException>(() => oversized.Enqueue(new byte[5]));
    }
}
