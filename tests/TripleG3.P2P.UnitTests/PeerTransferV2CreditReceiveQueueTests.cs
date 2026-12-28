using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class PeerTransferV2CreditReceiveQueueTests
{
    [Fact]
    public async Task Credit_stays_charged_after_dequeue_until_lease_is_released_and_advertised()
    {
        using PeerTransferV2CreditReceiveQueue queue = new(2, 4);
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
        using PeerTransferV2CreditReceiveQueue queue = new(1, 4);
        queue.Enqueue(new byte[] { 1 });
        using var held = (await queue.ReadAsync())!;
        Task<PeerTransferV2CreditReceiveQueue.Lease?> waiting = queue.ReadAsync().AsTask();
        Assert.Throws<InvalidDataException>(() => queue.Enqueue(new byte[] { 2 }));
        Assert.Throws<ObjectDisposedException>(() => held.Memory);
        await Assert.ThrowsAsync<InvalidDataException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        held.Dispose();
        Assert.Throws<InvalidDataException>(() => queue.TakeReturnedCredits());
    }

    [Fact]
    public async Task Unadvertised_released_credit_cannot_authorize_a_frame()
    {
        using PeerTransferV2CreditReceiveQueue queue = new(1, 4);
        queue.Enqueue(new byte[] { 1 });
        using var lease = (await queue.ReadAsync())!;
        lease.Dispose();
        Assert.Throws<InvalidDataException>(() => queue.Enqueue(new byte[] { 2 }));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await queue.ReadAsync());
    }

    [Fact]
    public async Task Cancellation_does_not_consume_credit_or_dequeue_buffer()
    {
        using PeerTransferV2CreditReceiveQueue queue = new(1, 4);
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
        using PeerTransferV2CreditReceiveQueue queue = new(2, 4);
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
        PeerTransferV2CreditReceiveQueue queue = new(1, 4);
        queue.Enqueue(new byte[] { 1 });
        var lease = (await queue.ReadAsync())!;
        Task<PeerTransferV2CreditReceiveQueue.Lease?>[] waiters = Enumerable.Range(0, 5).Select(_ => queue.ReadAsync().AsTask()).ToArray();
        queue.Dispose();
        queue.Dispose();
        Assert.Throws<ObjectDisposedException>(() => lease.Memory);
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
        using PeerTransferV2CreditReceiveQueue queue = new(1, 4);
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
        using PeerTransferV2CreditReceiveQueue queue = new(count, 4);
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
            PeerTransferV2CreditReceiveQueue queue = new(1, 4);
            queue.Enqueue(new byte[] { 1 });
            var lease = (await queue.ReadAsync())!;
            Parallel.Invoke(lease.Dispose, queue.Dispose);
            Assert.Throws<ObjectDisposedException>(() => lease.Memory);
            Assert.Throws<ObjectDisposedException>(() => queue.TakeReturnedCredits());
            lease.Dispose();
        }
    }

    [Fact]
    public async Task Malformed_frames_and_invalid_limits_are_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PeerTransferV2CreditReceiveQueue(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PeerTransferV2CreditReceiveQueue(1025, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PeerTransferV2CreditReceiveQueue(1, 0));
        using PeerTransferV2CreditReceiveQueue empty = new(1, 4);
        Assert.Throws<InvalidDataException>(() => empty.Enqueue(ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await empty.ReadAsync());
        using PeerTransferV2CreditReceiveQueue oversized = new(1, 4);
        Assert.Throws<InvalidDataException>(() => oversized.Enqueue(new byte[5]));
    }
}
