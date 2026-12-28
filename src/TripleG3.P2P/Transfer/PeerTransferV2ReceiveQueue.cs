using System.Threading.Channels;

namespace TripleG3.P2P.Transfer;

// Unwired receive primitive. The frame dispatcher must call Enqueue in wire order and treat
// overflow or malformed input as a connection-fatal protocol violation. A compliant sender needs
// negotiated per-transfer credit; this queue alone does not provide or enforce wire credit. The
// caller must bound queue count, wire-frame allocation and outstanding consumed buffers separately.
// Ordering is enqueue linearization order; concurrent producer and consumer scheduling is not fair.
internal sealed class PeerTransferV2ReceiveQueue : IDisposable
{
    private readonly object gate = new();
    private readonly Channel<byte[]> channel;
    private readonly int maximumFrameBytes;
    private readonly int maximumQueuedBytes;
    private readonly int maximumQueuedFrames;
    private int queuedBytes;
    private int queuedFrames;
    private bool closed;
    private bool disposed;
    private Exception? failure;

    internal PeerTransferV2ReceiveQueue(int maximumQueuedFrames, int maximumQueuedBytes, int maximumFrameBytes)
    {
        if (maximumQueuedFrames < 1) throw new ArgumentOutOfRangeException(nameof(maximumQueuedFrames));
        if (maximumQueuedBytes < 1) throw new ArgumentOutOfRangeException(nameof(maximumQueuedBytes));
        if (maximumFrameBytes < 1 || maximumFrameBytes > maximumQueuedBytes) throw new ArgumentOutOfRangeException(nameof(maximumFrameBytes));
        this.maximumQueuedFrames = maximumQueuedFrames;
        this.maximumQueuedBytes = maximumQueuedBytes;
        this.maximumFrameBytes = maximumFrameBytes;
        channel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    // The dispatcher never waits for a consumer. Bytes are copied so later caller mutation cannot
    // change queued frames. Exceeding either bound closes the queue and discards buffered data.
    internal void Enqueue(ReadOnlyMemory<byte> frame)
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(PeerTransferV2ReceiveQueue));
            if (closed) throw new InvalidOperationException("The receive queue is closed.");
            if (frame.Length == 0 || frame.Length > maximumFrameBytes || queuedFrames == maximumQueuedFrames || frame.Length > maximumQueuedBytes - queuedBytes)
            {
                InvalidDataException error = new("Invalid receive frame or receive queue limit exceeded.");
                AbortLocked(error);
                throw error;
            }
            byte[] copy = frame.ToArray();
            queuedFrames++;
            queuedBytes += copy.Length;
            if (!channel.Writer.TryWrite(copy)) throw new InvalidOperationException("The receive queue unexpectedly closed.");
        }
    }

    // One invocation dequeues at most one frame. Cancellation never consumes a frame by itself.
    internal async ValueTask<ReadOnlyMemory<byte>?> ReadAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (disposed) throw new ObjectDisposedException(nameof(PeerTransferV2ReceiveQueue));
                if (failure is not null) throw new InvalidDataException("The receive queue failed.", failure);
                if (channel.Reader.TryRead(out byte[]? frame))
                {
                    queuedFrames--;
                    queuedBytes -= frame.Length;
                    return frame;
                }
                if (closed) return null;
            }
            await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Completion preserves queued frames; disposal and protocol failure discard them.
    internal void Complete()
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(PeerTransferV2ReceiveQueue));
            if (closed) return;
            closed = true;
            channel.Writer.TryComplete();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            AbortLocked(new ObjectDisposedException(nameof(PeerTransferV2ReceiveQueue)));
        }
    }

    private void AbortLocked(Exception error)
    {
        closed = true;
        failure = error;
        while (channel.Reader.TryRead(out _)) { }
        queuedFrames = 0;
        queuedBytes = 0;
        channel.Writer.TryComplete();
    }
}
