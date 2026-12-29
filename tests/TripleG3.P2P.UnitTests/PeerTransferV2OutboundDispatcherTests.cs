using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class PeerTransferV2OutboundDispatcherTests
{
    private static readonly PeerTransferV2Id Id = new(Guid.NewGuid(), PeerTransferV2Origin.Initiator, 1);
    private static PeerTransferV2Frame Frame(PeerTransferV2FrameKind kind, params byte[] payload) => new(kind, Id, payload);

    [Fact]
    public async Task Frames_are_written_in_admission_order_including_control_and_payload_is_copied()
    {
        using var stream = new ControlledStream();
        await using var dispatcher = new PeerTransferV2OutboundDispatcher(stream, 4, 256, 32);
        byte[] data = [1, 2];
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Data, data), out var dataWritten));
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.SenderCompleted), out var terminalWritten));
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Fence), out var fenceWritten));
        data[0] = 9;
        stream.Resume();
        await Task.WhenAll(dataWritten, terminalWritten, fenceWritten).WaitAsync(TimeSpan.FromSeconds(5));
        using var reader = new MemoryStream(stream.GetBytes());
        var first = await PeerTransferV2Wire.ReadAsync(reader, 32, default);
        var second = await PeerTransferV2Wire.ReadAsync(reader, 32, default);
        var third = await PeerTransferV2Wire.ReadAsync(reader, 32, default);
        Assert.Equal(PeerTransferV2FrameKind.Data, first.Kind);
        Assert.Equal(new byte[] { 1, 2 }, first.Payload.ToArray());
        Assert.Equal(PeerTransferV2FrameKind.SenderCompleted, second.Kind);
        Assert.Equal(PeerTransferV2FrameKind.Fence, third.Kind);
    }

    [Fact]
    public async Task Admission_bounds_include_inflight_and_recover_after_write()
    {
        using var stream = new ControlledStream();
        await using var dispatcher = new PeerTransferV2OutboundDispatcher(stream, 2, 74, 32);
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Data, 1), out var first));
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Data, 2), out var second));
        Assert.False(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Fence), out _));
        stream.Resume();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Fence), out var third));
        await third.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Byte_limit_applies_even_when_frame_slots_remain()
    {
        using var stream = new ControlledStream();
        await using var dispatcher = new PeerTransferV2OutboundDispatcher(stream, 8, 40, 32);
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Data, 1, 2, 3, 4), out var written));
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Fence), out _));
        stream.Resume();
        await written.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Teardown_fails_inflight_and_pending_writes_and_is_idempotent()
    {
        using var stream = new ControlledStream();
        var dispatcher = new PeerTransferV2OutboundDispatcher(stream, 3, 256, 32);
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Data, 1), out var first));
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Fence), out var second));
        await Task.WhenAll(dispatcher.DisposeAsync().AsTask(), dispatcher.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(await Record.ExceptionAsync(() => first.WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.NotNull(await Record.ExceptionAsync(() => second.WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.Throws<InvalidOperationException>(() => dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Fence), out _));
    }

    [Fact]
    public async Task Write_failure_fails_queued_work_and_closes_admission()
    {
        using var stream = new ControlledStream(fail: true);
        await using var dispatcher = new PeerTransferV2OutboundDispatcher(stream, 3, 256, 32);
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Data, 1), out var first));
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Fence), out var second));
        stream.Resume();
        await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<IOException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsType<IOException>(await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Throws<InvalidOperationException>(() => dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Fence), out _));
    }

    [Fact]
    public async Task Concurrent_producers_respect_atomic_capacity()
    {
        using var stream = new ControlledStream();
        await using var dispatcher = new PeerTransferV2OutboundDispatcher(stream, 8, 1024, 32);
        var results = new System.Collections.Concurrent.ConcurrentBag<Task>();
        Parallel.For(0, 100, _ => { if (dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Data, 1), out var task)) results.Add(task); });
        Assert.Equal(8, results.Count);
        stream.Resume();
        await Task.WhenAll(results).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(38)]
    public async Task Partial_header_or_payload_write_failure_fails_pending_work(int failAfter)
    {
        using var stream = new PartialFailureStream(failAfter);
        await using var dispatcher = new PeerTransferV2OutboundDispatcher(stream, 4, 256, 32);
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Data, 1, 2, 3, 4), out var first));
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(dispatcher.TryEnqueue(Frame(PeerTransferV2FrameKind.Fence), out var second));
        stream.Resume();
        await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<IOException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(failAfter, stream.BytesWritten);
        Assert.IsType<IOException>(await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class PartialFailureStream(int limit) : Stream
    {
        private readonly TaskCompletionSource<bool> resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int BytesWritten { get; private set; }
        internal void Resume() => resume.TrySetResult(true);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(true);
            await resume.Task.WaitAsync(cancellationToken);
            int remaining = limit - BytesWritten;
            if (buffer.Length > remaining)
            {
                BytesWritten += remaining;
                throw new IOException("Injected partial write failure.");
            }
            BytesWritten += buffer.Length;
        }
        protected override void Dispose(bool disposing) { if (disposing) resume.TrySetResult(true); base.Dispose(disposing); }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class ControlledStream(bool fail = false) : Stream
    {
        private readonly MemoryStream output = new();
        private readonly TaskCompletionSource<bool> resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Resume() => resume.TrySetResult(true);
        internal byte[] GetBytes() => output.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(true);
            await resume.Task.WaitAsync(cancellationToken);
            if (fail) throw new IOException("fixture write failure");
            await output.WriteAsync(buffer, cancellationToken);
        }
        protected override void Dispose(bool disposing) { if (disposing) resume.TrySetResult(true); base.Dispose(disposing); }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
