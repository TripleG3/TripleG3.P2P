namespace TripleG3.P2P.Maui;

/// <summary>The result of one application-owned connection attempt.</summary>
public enum P2PSessionResult
{
    /// <summary>The connection ended and the host permits another attempt.</summary>
    Retry,
    /// <summary>The operation ended and must not be retried.</summary>
    Complete
}

public enum P2PSupervisorState { Stopped, Connecting, WaitingToRetry, Suspended, Completed, Failed }

/// <summary>A snapshot; sequence numbers can be used to order asynchronous notifications.</summary>
public sealed record P2PSupervisorSnapshot(long Sequence, P2PSupervisorState State, Exception? Error = null);

/// <summary>
/// Serializes attempts for one user-requested operation. The runner owns authentication,
/// session use and disposal; it must honor cancellation promptly before returning.
/// </summary>
public sealed class P2PSessionSupervisor : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<P2PSessionResult>> runner;
    private readonly bool continueInBackground;
    private readonly TimeSpan initialDelay;
    private readonly TimeSpan maximumDelay;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object stateGate = new();
    private CancellationTokenSource? cancellation;
    private Task? worker;
    private bool desired;
    private bool foreground = true;
    private bool systemAvailable = true;
    private bool disposed;
    private P2PSupervisorSnapshot snapshot = new(0, P2PSupervisorState.Stopped);

    public P2PSessionSupervisor(Func<CancellationToken, Task<P2PSessionResult>> runner,
        bool continueInBackground = false, TimeSpan? initialRetryDelay = null, TimeSpan? maximumRetryDelay = null)
    {
        this.runner = runner ?? throw new ArgumentNullException(nameof(runner));
        this.continueInBackground = continueInBackground;
        initialDelay = initialRetryDelay ?? TimeSpan.FromSeconds(1);
        maximumDelay = maximumRetryDelay ?? TimeSpan.FromSeconds(30);
        if (initialDelay <= TimeSpan.Zero || maximumDelay < initialDelay || maximumDelay > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(initialRetryDelay), "Retry delays must be positive, ordered and no greater than one day.");
    }

    /// <summary>Events are delivered asynchronously and may arrive out of order; inspect Sequence.</summary>
    public event EventHandler<P2PSupervisorSnapshot>? StateChanged;
    public P2PSupervisorSnapshot Snapshot { get { lock (stateGate) return snapshot; } }

    /// <summary>Explicitly requests the operation. Registration or construction never starts it.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            desired = true;
            if (worker is { IsCompleted: false })
            {
                if (Snapshot.State is not (P2PSupervisorState.Completed or P2PSupervisorState.Failed)) return;
                await worker.ConfigureAwait(false);
            }
            if (!systemAvailable || (!foreground && !continueInBackground)) { Publish(P2PSupervisorState.Suspended); return; }
            StartWorker();
        }
        finally { gate.Release(); }
    }

    /// <summary>Changes application-wide visibility, not merely one window's focus.</summary>
    public async Task SetForegroundAsync(bool visible, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            foreground = visible;
            await ReconcileAvailabilityAsync().ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    /// <summary>Suspends or resumes requested work across an operating-system power transition.</summary>
    internal async Task SetSystemAvailableAsync(bool available, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            systemAvailable = available;
            await ReconcileAvailabilityAsync().ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task ReconcileAvailabilityAsync()
    {
        if (!desired) return;
        if (!systemAvailable || (!foreground && !continueInBackground))
        {
            await StopWorkerAsync().ConfigureAwait(false);
            if (Snapshot.State is P2PSupervisorState.Completed or P2PSupervisorState.Failed) { desired = false; return; }
            Publish(P2PSupervisorState.Suspended);
        }
        else if (worker is null || worker.IsCompleted)
        {
            if (Snapshot.State is P2PSupervisorState.Completed or P2PSupervisorState.Failed) { desired = false; return; }
            StartWorker();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (disposed) return;
            desired = false;
            await StopWorkerAsync().ConfigureAwait(false);
            if (Snapshot.State != P2PSupervisorState.Failed)
                Publish(P2PSupervisorState.Stopped);
        }
        finally { gate.Release(); }
    }

    internal async Task StopForServiceAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            desired = false;
            await StopWorkerAsync().ConfigureAwait(false);
            if (Snapshot.State is not (P2PSupervisorState.Completed or P2PSupervisorState.Failed))
                Publish(P2PSupervisorState.Stopped);
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            desired = false;
            await StopWorkerAsync().ConfigureAwait(false);
            if (Snapshot.State is not (P2PSupervisorState.Completed or P2PSupervisorState.Failed))
                Publish(P2PSupervisorState.Stopped);
        }
        finally { gate.Release(); }
    }

    private void StartWorker()
    {
        cancellation?.Dispose();
        cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        worker = Task.Run(() => RunAsync(token));
    }

    private async Task StopWorkerAsync()
    {
        Exception? cancellationError = null;
        if (cancellation is not null)
        {
            try { await cancellation.CancelAsync().ConfigureAwait(false); }
            catch (Exception error) { cancellationError = error; }
        }
        try { if (worker is not null) await worker.ConfigureAwait(false); }
        finally
        {
            cancellation?.Dispose();
            cancellation = null;
            worker = null;
        }
        if (cancellationError is not null) throw new InvalidOperationException("A session cancellation callback failed.", cancellationError);
    }

    private async Task RunAsync(CancellationToken token)
    {
        var delay = initialDelay;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Publish(P2PSupervisorState.Connecting);
                var result = await runner(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (result == P2PSessionResult.Complete) { Publish(P2PSupervisorState.Completed); return; }
                if (result != P2PSessionResult.Retry) throw new InvalidOperationException("Invalid session result.");
                Publish(P2PSupervisorState.WaitingToRetry);
                await Task.Delay(delay, token).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(maximumDelay.Ticks, delay.Ticks * 2));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Publish(P2PSupervisorState.Failed, error); }
    }

    private void Publish(P2PSupervisorState state, Exception? error = null)
    {
        P2PSupervisorSnapshot next;
        EventHandler<P2PSupervisorSnapshot>? handlers;
        lock (stateGate)
        {
            next = snapshot = new(snapshot.Sequence + 1, state, error);
            handlers = StateChanged;
        }
        if (handlers is null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            foreach (EventHandler<P2PSupervisorSnapshot> handler in handlers.GetInvocationList())
                try { handler(this, next); } catch { }
        });
    }
}
