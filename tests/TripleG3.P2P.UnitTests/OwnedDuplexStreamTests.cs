using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class OwnedDuplexStreamTests
{
    [Fact]
    public async Task CloseInterruptsAndDrainsAllAdmittedOperations()
    {
        var inner = new PendingStream();
        var aborts = 0;
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new OwnedDuplexStream(inner, () => { Interlocked.Increment(ref aborts); aborted.TrySetResult(); });
        Task<int> read = stream.ReadAsync(new byte[1]).AsTask();
        Task write = stream.WriteAsync(new byte[1]).AsTask();
        Task flush = stream.FlushAsync();

        Task close = stream.CloseAsync();
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, aborts);
        Assert.False(close.IsCompleted);
        Assert.False(stream.CanRead);
        Assert.False(stream.CanWrite);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(new byte[1]).AsTask());

        inner.ReadFinished.SetResult();
        inner.WriteFinished.SetResult();
        await read;
        await write;
        Assert.False(close.IsCompleted);
        inner.FlushFinished.SetResult();
        await flush;
        await close;
        await stream.CloseAsync();
        Assert.Equal(1, aborts);
        Assert.Equal(1, inner.DisposeCount);
    }

    [Fact]
    public async Task AbortReleasesCancellationIgnoringOperations()
    {
        var inner = new PendingStream();
        var stream = new OwnedDuplexStream(inner, () =>
        {
            inner.ReadFinished.TrySetResult();
            inner.WriteFinished.TrySetResult();
            inner.FlushFinished.TrySetResult();
        });
        using var cancellation = new CancellationTokenSource();
        Task<int> read = stream.ReadAsync(new byte[1], cancellation.Token).AsTask();
        Task write = stream.WriteAsync(new byte[1], cancellation.Token).AsTask();
        Task flush = stream.FlushAsync(cancellation.Token);
        cancellation.Cancel();
        Assert.False(read.IsCompleted);
        Assert.False(write.IsCompleted);
        Assert.False(flush.IsCompleted);
        await stream.CloseAsync();
        await Task.WhenAll(read, write, flush);
    }

    [Fact]
    public async Task CancelledWaitDoesNotCancelOrClaimCleanup()
    {
        var inner = new PendingStream();
        var stream = new OwnedDuplexStream(inner, () => { });
        Task<int> read = stream.ReadAsync(new byte[1]).AsTask();
        using var cancellation = new CancellationTokenSource();
        Task wait = stream.CloseAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Task later = stream.CloseAsync();
        Assert.False(later.IsCompleted);
        inner.ReadFinished.SetResult();
        await read;
        await later;
    }

    [Fact]
    public async Task ClosePreservesBothFailuresAndStillWaitsForDrain()
    {
        var inner = new PendingStream { DisposeFailure = new IOException("dispose") };
        var abortFailure = new InvalidOperationException("abort");
        var stream = new OwnedDuplexStream(inner, () => throw abortFailure);
        Task write = stream.WriteAsync(new byte[1]).AsTask();
        Task close = stream.CloseAsync();
        Assert.False(close.IsCompleted);
        inner.WriteFinished.SetResult();
        await write;
        var first = await Assert.ThrowsAsync<AggregateException>(() => close);
        Assert.Same(abortFailure, first.InnerExceptions[0]);
        Assert.Same(inner.DisposeFailure, first.InnerExceptions[1]);
        var second = await Assert.ThrowsAsync<AggregateException>(() => stream.DisposeAsync().AsTask());
        Assert.Same(first, second);
        Assert.Equal(1, inner.DisposeCount);
    }

    [Fact]
    public async Task ConcurrentCloseCallsShareOneCleanup()
    {
        var inner = new PendingStream();
        int aborts = 0;
        var stream = new OwnedDuplexStream(inner, () => Interlocked.Increment(ref aborts));
        Task flush = stream.FlushAsync();
        var callers = Enumerable.Range(0, 20).Select(_ => Task.Run(() => stream.CloseAsync())).ToArray();
        await Task.WhenAll(callers.Select(async call =>
        {
            while (Volatile.Read(ref aborts) == 0) await Task.Yield();
            Assert.False(call.IsCompleted);
        }));
        inner.FlushFinished.SetResult();
        await flush;
        await Task.WhenAll(callers);
        Assert.Equal(1, aborts);
        Assert.Equal(1, inner.DisposeCount);
    }

    [Fact]
    public void InvalidConstructionDoesNotDisposeStream()
    {
        var inner = new PendingStream();
        Assert.Throws<ArgumentNullException>(() => new OwnedDuplexStream(inner, null!));
        Assert.Equal(0, inner.DisposeCount);
    }

    private sealed class PendingStream : Stream
    {
        public TaskCompletionSource ReadFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WriteFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FlushFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? DisposeFailure { get; init; }
        public int DisposeCount { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await ReadFinished.Task;
            return 0;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => await WriteFinished.Task;
        public override async Task FlushAsync(CancellationToken cancellationToken) => await FlushFinished.Task;
        public override ValueTask DisposeAsync()
        {
            DisposeCount++;
            return DisposeFailure is null ? ValueTask.CompletedTask : ValueTask.FromException(DisposeFailure);
        }
    }
}
