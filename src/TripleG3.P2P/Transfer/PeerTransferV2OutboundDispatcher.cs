using System.Threading.Channels;

namespace TripleG3.P2P.Transfer;

// Unwired single-writer dispatcher. Admission is nonblocking and bounded by both frame count and
// bytes, including the in-flight write. No caller cancellation is accepted after admission: once
// admitted a frame must be written or the transport closed. Callers must serialize protocol state,
// acquire transfer write leases before admission, and wait for drain before admitting fences.
internal sealed class PeerTransferV2OutboundDispatcher : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Stream stream;
    private readonly int maxFrames;
    private readonly long maxBytes;
    private readonly int maxPayload;
    private readonly Func<PeerTransferV2Frame, CancellationToken, ValueTask>? afterFrameWrite;
    private readonly Channel<Item> queue = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions
    {
        SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false
    });
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task writer;
    private int frames;
    private long bytes;
    private bool closed;
    private Task? disposal;
    private readonly TaskCompletionSource<Exception?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Unexpected termination must cause the enclosing session to close its read side and transfers.
    internal Task<Exception?> Completion => completion.Task;

    internal PeerTransferV2OutboundDispatcher(Stream stream, int maxFrames, long maxBytes, int maxPayload,
        Func<PeerTransferV2Frame, CancellationToken, ValueTask>? afterFrameWrite = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite) throw new ArgumentException("A writable stream is required.", nameof(stream));
        if (maxFrames < 1) throw new ArgumentOutOfRangeException(nameof(maxFrames));
        if (maxPayload is < 1 or > PeerTransferV2Wire.HardMaximumPayloadBytes) throw new ArgumentOutOfRangeException(nameof(maxPayload));
        if (maxBytes < PeerTransferV2Wire.HeaderBytes) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        this.stream = stream;
        this.maxFrames = maxFrames;
        this.maxBytes = maxBytes;
        this.maxPayload = maxPayload;
        this.afterFrameWrite = afterFrameWrite;
        writer = WriteLoopAsync();
    }

    // A full queue is an immediate admission failure, not a dropped frame. No protocol action may
    // be committed before this succeeds unless the caller terminates the session on failure.
    internal bool TryEnqueue(PeerTransferV2Frame frame, out Task written)
    {
        lock (gate)
        {
            if (closed) throw new InvalidOperationException("The v2 dispatcher is closed.");
            if (frame.Kind is >= PeerTransferV2FrameKind.Hello and <= PeerTransferV2FrameKind.ConfirmReply ||
                !Enum.IsDefined(frame.Kind) || frame.Id.Epoch == Guid.Empty || frame.Id.Sequence == 0 ||
                frame.Id.Origin is not (PeerTransferV2Origin.Initiator or PeerTransferV2Origin.Acceptor) || frame.Payload.Length > maxPayload)
                throw new InvalidDataException("Invalid outbound transfer frame.");
            long size = (long)PeerTransferV2Wire.HeaderBytes + frame.Payload.Length;
            if (frames == maxFrames || size > maxBytes - bytes)
            {
                written = Task.CompletedTask;
                return false;
            }
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new Item(frame with { Payload = frame.Payload.ToArray() }, size, completion);
            frames++;
            bytes += size;
            if (!queue.Writer.TryWrite(item)) throw new InvalidOperationException("The v2 dispatcher unexpectedly closed.");
            written = completion.Task;
            return true;
        }
    }

    private async Task WriteLoopAsync()
    {
        await Task.Yield();
        Item? current = null;
        try
        {
            await foreach (Item item in queue.Reader.ReadAllAsync(shutdown.Token).ConfigureAwait(false))
            {
                current = item;
                await PeerTransferV2Wire.WriteAsync(stream, item.Frame, maxPayload, shutdown.Token).ConfigureAwait(false);
                if (afterFrameWrite is not null) await afterFrameWrite(item.Frame, shutdown.Token).ConfigureAwait(false);
                lock (gate)
                {
                    if (closed) throw new OperationCanceledException("The v2 dispatcher closed during a write.");
                    frames--;
                    bytes -= item.Size;
                    item.Completion.TrySetResult(true);
                    current = null;
                }
            }
            lock (gate)
            {
                while (queue.Reader.TryRead(out Item? pending))
                    pending.Completion.TrySetException(new OperationCanceledException("The v2 dispatcher closed before writing the frame."));
                frames = 0;
                bytes = 0;
            }
            completion.TrySetResult(null);
        }
        catch (Exception error)
        {
            lock (gate)
            {
                closed = true;
                queue.Writer.TryComplete();
                if (current is not null) current.Completion.TrySetException(error);
                while (queue.Reader.TryRead(out Item? item)) item.Completion.TrySetException(error);
                frames = 0;
                bytes = 0;
            }
            try { stream.Dispose(); } catch { }
            completion.TrySetResult(error);
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource<bool> finished;
        lock (gate)
        {
            if (disposal is not null) return new(disposal);
            closed = true;
            queue.Writer.TryComplete();
            finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = finished.Task;
        }
        _ = FinishDisposalAsync(finished);
        return new(finished.Task);
    }

    private async Task FinishDisposalAsync(TaskCompletionSource<bool> completion)
    {
        try
        {
            shutdown.Cancel();
            try { stream.Dispose(); } catch { }
            await writer.ConfigureAwait(false);
            completion.TrySetResult(true);
        }
        catch (Exception error) { completion.TrySetException(error); }
        finally { shutdown.Dispose(); }
    }

    private sealed record Item(PeerTransferV2Frame Frame, long Size, TaskCompletionSource<bool> Completion);
}
