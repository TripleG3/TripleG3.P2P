namespace TripleG3.P2P.Transfer;

/// <summary>An exclusively owned duplex stream with interruptible, drain-aware teardown.</summary>
/// <remarks>
/// This adapter performs no authentication, encryption, authorization, or security attestation.
/// The host is responsible for all such properties and must not use, dispose, or wrap the underlying
/// stream separately after construction. The host-supplied abort callback must return promptly, permanently
/// disable new underlying I/O, and interrupt all underlying reads, writes, and flushes, even when they
/// ignore cancellation. An operation admitted immediately before close can reach the underlying stream
/// after abort has started, so abort must also reject or interrupt that race. The stream's asynchronous
/// disposal must also complete promptly. Neither callback may reenter this adapter's close. If these
/// requirements are not met, cleanup can remain incomplete indefinitely.
/// </remarks>
public sealed class OwnedDuplexStream : Stream
{
    private readonly Stream inner;
    private readonly Action abort;
    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? closeCompletion;
    private int activeOperations;

    /// <summary>Transfers exclusive ownership of a readable and writable stream to the adapter.</summary>
    /// <param name="stream">The stream to own. Ownership remains with the caller if validation fails.</param>
    /// <param name="abort">A prompt, non-reentrant host operation that interrupts pending I/O.</param>
    public OwnedDuplexStream(Stream stream, Action abort)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(abort);
        if (!stream.CanRead || !stream.CanWrite)
            throw new ArgumentException("A readable and writable duplex stream is required.", nameof(stream));
        inner = stream;
        this.abort = abort;
    }

    public override bool CanRead { get { lock (gate) return closeCompletion is null && inner.CanRead; } }
    public override bool CanWrite { get { lock (gate) return closeCompletion is null && inner.CanWrite; } }
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        EnterOperation();
        try { return inner.Read(buffer, offset, count); }
        finally { ExitOperation(); }
    }

    public override int Read(Span<byte> buffer)
    {
        EnterOperation();
        try { return inner.Read(buffer); }
        finally { ExitOperation(); }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        EnterOperation();
        try { inner.Write(buffer, offset, count); }
        finally { ExitOperation(); }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnterOperation();
        try { inner.Write(buffer); }
        finally { ExitOperation(); }
    }

    public override void Flush()
    {
        EnterOperation();
        try { inner.Flush(); }
        finally { ExitOperation(); }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnterOperation();
        try { return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); }
        finally { ExitOperation(); }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnterOperation();
        try { await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false); }
        finally { ExitOperation(); }
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        EnterOperation();
        try { await inner.FlushAsync(cancellationToken).ConfigureAwait(false); }
        finally { ExitOperation(); }
    }

    /// <summary>Interrupts and disposes the owned stream, then waits for all admitted I/O to finish.</summary>
    /// <remarks>
    /// Cancellation only stops this caller's wait; it never cancels or implies completion of cleanup.
    /// Every later close observes the same eventual result, including any cleanup failure. A failed abort
    /// or disposal is reported only after all admitted operations have actually finished.
    /// </remarks>
    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource completion;
        bool start = false;
        lock (gate)
        {
            if (closeCompletion is null)
            {
                closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                start = true;
                if (activeOperations == 0) drained.TrySetResult();
            }
            completion = closeCompletion;
        }
        if (start) _ = CompleteCloseAsync(completion);
        return cancellationToken.CanBeCanceled ? completion.Task.WaitAsync(cancellationToken) : completion.Task;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) CloseAsync().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync() => new(CloseAsync());

    private void EnterOperation()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closeCompletion is not null, this);
            activeOperations++;
        }
    }

    private void ExitOperation()
    {
        lock (gate)
        {
            activeOperations--;
            if (closeCompletion is not null && activeOperations == 0) drained.TrySetResult();
        }
    }

    private async Task CompleteCloseAsync(TaskCompletionSource completion)
    {
        await Task.Yield();
        Exception? abortError = null;
        Exception? disposeError = null;
        try { abort(); }
        catch (Exception error) { abortError = error; }
        try { await inner.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { disposeError = error; }
        await drained.Task.ConfigureAwait(false);
        if (abortError is not null && disposeError is not null)
            completion.TrySetException(new AggregateException("Both abort and stream disposal failed.", abortError, disposeError));
        else if (abortError is not null || disposeError is not null)
            completion.TrySetException(abortError ?? disposeError!);
        else
            completion.TrySetResult();
    }
}
