using System.Buffers.Binary;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class PeerTransferV2ReceiveQueueTests
{
    [Fact]
    public async Task Frames_are_copied_and_delivered_in_order_before_completion()
    {
        using PeerTransferV2ReceiveQueue queue = new(3, 8, 4);
        byte[] first = [1, 2];
        queue.Enqueue(first);
        queue.Enqueue(new byte[] { 3, 4, 5 });
        first[0] = 9;
        queue.Complete();
        Assert.Equal(new byte[] { 1, 2 }, (await queue.ReadAsync())!.Value.ToArray());
        Assert.Equal(new byte[] { 3, 4, 5 }, (await queue.ReadAsync())!.Value.ToArray());
        Assert.Null(await queue.ReadAsync());
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(new byte[] { 1 }));
    }

    [Theory]
    [InlineData(1, 10, 5, 1, 1)]
    [InlineData(3, 5, 4, 3, 3)]
    public async Task Overflow_aborts_and_discards_queued_frames(int frames, int bytes, int maxFrame, int first, int second)
    {
        using PeerTransferV2ReceiveQueue queue = new(frames, bytes, maxFrame);
        queue.Enqueue(new byte[first]);
        Assert.Throws<InvalidDataException>(() => queue.Enqueue(new byte[second]));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await queue.ReadAsync());
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(new byte[] { 1 }));
    }

    [Fact]
    public async Task Invalid_frames_fail_closed_without_preventing_other_queues_from_progressing()
    {
        using PeerTransferV2ReceiveQueue stalled = new(1, 4, 4);
        using PeerTransferV2ReceiveQueue healthy = new(2, 8, 4);
        stalled.Enqueue(new byte[] { 1 });
        healthy.Enqueue(new byte[] { 2 });
        Assert.Throws<InvalidDataException>(() => stalled.Enqueue(new byte[] { 3 }));
        healthy.Enqueue(new byte[] { 4 });
        Assert.Equal(new byte[] { 2 }, (await healthy.ReadAsync())!.Value.ToArray());
        Assert.Equal(new byte[] { 4 }, (await healthy.ReadAsync())!.Value.ToArray());
        using PeerTransferV2ReceiveQueue empty = new(1, 4, 4);
        Task<ReadOnlyMemory<byte>?> waiting = empty.ReadAsync().AsTask();
        Assert.Throws<InvalidDataException>(() => empty.Enqueue(ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<InvalidDataException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        using PeerTransferV2ReceiveQueue oversized = new(1, 4, 4);
        Assert.Throws<InvalidDataException>(() => oversized.Enqueue(new byte[5]));
    }

    [Fact]
    public async Task Cancellation_does_not_remove_a_frame_or_cancel_other_readers()
    {
        using PeerTransferV2ReceiveQueue queue = new(2, 8, 4);
        using CancellationTokenSource cancelled = new();
        Task<ReadOnlyMemory<byte>?> first = queue.ReadAsync(cancelled.Token).AsTask();
        Task<ReadOnlyMemory<byte>?> second = queue.ReadAsync().AsTask();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        queue.Enqueue(new byte[] { 42 });
        Assert.Equal(new byte[] { 42 }, (await second.WaitAsync(TimeSpan.FromSeconds(5)))!.Value.ToArray());
        queue.Enqueue(new byte[] { 7 });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await queue.ReadAsync(cancelled.Token));
        Assert.Equal(new byte[] { 7 }, (await queue.ReadAsync())!.Value.ToArray());
    }

    [Fact]
    public async Task Dispose_wakes_readers_and_discards_data_even_after_completion()
    {
        PeerTransferV2ReceiveQueue queue = new(1, 4, 4);
        Task<ReadOnlyMemory<byte>?>[] waiters = Enumerable.Range(0, 4).Select(_ => queue.ReadAsync().AsTask()).ToArray();
        queue.Dispose();
        queue.Dispose();
        foreach (var waiter in waiters)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Throws<ObjectDisposedException>(() => queue.Enqueue(new byte[] { 1 }));
        PeerTransferV2ReceiveQueue completed = new(1, 4, 4);
        completed.Enqueue(new byte[] { 1 });
        completed.Complete();
        completed.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await completed.ReadAsync());
    }

    [Fact]
    public async Task Concurrent_producers_preserve_each_producers_order_without_losing_frames()
    {
        const int producers = 8, frames = 100;
        using PeerTransferV2ReceiveQueue queue = new(producers * frames, producers * frames * 8, 8);
        Task[] writers = Enumerable.Range(0, producers).Select(producer => Task.Run(() =>
        {
            for (int i = 0; i < frames; i++)
            {
                byte[] payload = new byte[8];
                BinaryPrimitives.WriteInt32LittleEndian(payload, producer);
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), i);
                queue.Enqueue(payload);
            }
        })).ToArray();
        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(5));
        queue.Complete();
        int[] expected = new int[producers];
        for (int i = 0; i < producers * frames; i++)
        {
            byte[] payload = (await queue.ReadAsync())!.Value.ToArray();
            int producer = BinaryPrimitives.ReadInt32LittleEndian(payload);
            int sequence = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4));
            Assert.Equal(expected[producer]++, sequence);
        }
        Assert.All(expected, count => Assert.Equal(frames, count));
        Assert.Null(await queue.ReadAsync());
    }

    [Fact]
    public async Task Concurrent_producers_cannot_exceed_capacity_and_overflow_fails_closed()
    {
        using PeerTransferV2ReceiveQueue queue = new(1, 4, 4);
        using ManualResetEventSlim start = new(false);
        int accepted = 0, rejected = 0;
        Task[] producers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            start.Wait();
            try { queue.Enqueue(new byte[] { 1 }); Interlocked.Increment(ref accepted); }
            catch (InvalidDataException) { Interlocked.Increment(ref rejected); }
        })).ToArray();
        start.Set();
        await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, accepted);
        Assert.Equal(1, rejected);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await queue.ReadAsync());
    }

    [Fact]
    public async Task A_stalled_queue_does_not_delay_other_queues()
    {
        using PeerTransferV2ReceiveQueue stalled = new(1, 4, 4);
        using PeerTransferV2ReceiveQueue active = new(1, 4, 4);
        stalled.Enqueue(new byte[] { 1 });
        for (int i = 0; i < 100; i++)
        {
            active.Enqueue(new byte[] { (byte)i });
            Assert.Equal((byte)i, (await active.ReadAsync())!.Value.Span[0]);
        }
        Assert.Equal((byte)1, (await stalled.ReadAsync())!.Value.Span[0]);
    }
}
