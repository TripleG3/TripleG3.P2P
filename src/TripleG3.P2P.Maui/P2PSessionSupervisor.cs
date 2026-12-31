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
    private readonly TimeSpan? stopTimeout;
    private readonly Func<int, TimeSpan, TimeSpan>? retryDelay;
    private readonly TimeProvider clock;
    private readonly bool strictCleanup;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object stateGate = new();
    private CancellationTokenSource? cancellation;
    private Task? worker;
    private Task? draining;
    private volatile bool uncertain;
    private volatile bool stopTimedOut;
    private bool desired;
    private bool foreground = true;
    private bool systemAvailable = true;
    private bool disposed;
    private P2PSupervisorSnapshot snapshot = new(0, P2PSupervisorState.Stopped);

    public P2PSessionSupervisor(Func<CancellationToken, Task<P2PSessionResult>> runner,
        bool continueInBackground = false, TimeSpan? initialRetryDelay = null, TimeSpan? maximumRetryDelay = null)
        : this(runner, new P2PSupervisorOptions { ContinueInBackground = continueInBackground,
            InitialRetryDelay = initialRetryDelay ?? TimeSpan.FromSeconds(1), MaximumRetryDelay = maximumRetryDelay ?? TimeSpan.FromSeconds(30) }, false) { }

    /// <summary>Creates an explicitly configured supervisor without starting work.</summary>
    public P2PSessionSupervisor(Func<CancellationToken, Task<P2PSessionResult>> runner, P2PSupervisorOptions options)
        : this(runner, options, true) { }

    private P2PSessionSupervisor(Func<CancellationToken, Task<P2PSessionResult>> runner, P2PSupervisorOptions options, bool strictCleanup)
    {
        this.strictCleanup = strictCleanup;
        this.runner = runner ?? throw new ArgumentNullException(nameof(runner));
        ArgumentNullException.ThrowIfNull(options);
        continueInBackground = options.ContinueInBackground;
        initialDelay = options.InitialRetryDelay;
        maximumDelay = options.MaximumRetryDelay;
        if (initialDelay <= TimeSpan.Zero || maximumDelay < initialDelay || maximumDelay > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(options), "Retry delays must be positive, ordered and no greater than one day.");
        if (options.StopTimeout is { } timeout && (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromDays(1)))
            throw new ArgumentOutOfRangeException(nameof(options), "Stop timeout must be positive and no greater than one day.");
        stopTimeout = options.StopTimeout;
        retryDelay = options.RetryDelay;
        clock = options.TimeProvider ?? throw new ArgumentException("A time provider is required.", nameof(options));
    }

    /// <summary>Events are delivered asynchronously and may arrive out of order; inspect Sequence.</summary>
    public event EventHandler<P2PSupervisorSnapshot>? StateChanged;
    /// <summary>Optional privacy-safe diagnostic events; delivery may be out of order.</summary>
    public event EventHandler<P2PDiagnosticEvent>? Diagnostic;
    public P2PSupervisorSnapshot Snapshot { get { lock (stateGate) return snapshot; } }

    /// <summary>Explicitly requests the operation. Registration or construction never starts it.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (uncertain) throw new InvalidOperationException("A prior session has uncertain cleanup; replacement is prohibited.");
            desired = true;
            if (worker is { IsCompleted: false })
            {
                if (Snapshot.State is not (P2PSupervisorState.Completed or P2PSupervisorState.Failed)) return;
                await worker.ConfigureAwait(false);
            }
            if (uncertain) throw new InvalidOperationException("A prior session has uncertain cleanup; replacement is prohibited.");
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
        if (uncertain) { desired = false; return; }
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
            if (disposed)
            {
                if (uncertain) throw new InvalidOperationException("Session cleanup is uncertain; ownership is retained.");
                return;
            }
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
            if (disposed && draining is null)
            {
                if (uncertain) throw new InvalidOperationException("Session cleanup is uncertain; ownership is retained.");
                return;
            }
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
        if (draining is null)
        {
            if (uncertain && worker is null) throw new InvalidOperationException("Session cleanup is uncertain; ownership is retained.");
            CancellationTokenSource? source = cancellation;
            Task? ownedWorker = worker;
            draining = DrainWorkerAsync(source, ownedWorker);
        }
        Task ownedDrain = draining;
        try
        {
            if (stopTimeout is { } timeout)
            {
                try { await ownedDrain.WaitAsync(timeout, clock).ConfigureAwait(false); }
                catch (TimeoutException error) when (!ownedDrain.IsCompleted)
                {
                    uncertain = true;
                    stopTimedOut = true;
                    desired = false;
                    Publish(P2PSupervisorState.Failed, error);
                    PublishDiagnostic(Guid.Empty, P2PDiagnosticStage.StopTimedOut, timeout);
                    _ = ownedDrain.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    throw;
                }
            }
            else await ownedDrain.ConfigureAwait(false);
            if (Snapshot.State == P2PSupervisorState.Failed) desired = false;
            if (uncertain) throw new InvalidOperationException("Session cleanup is uncertain; ownership is retained.");
        }
        catch (TimeoutException) when (uncertain) { throw; }
        catch (InvalidOperationException) when (uncertain) { throw; }
        catch (Exception error)
        {
            uncertain = true;
            desired = false;
            Publish(P2PSupervisorState.Failed, error);
            throw;
        }
        finally
        {
            if (ownedDrain.IsCompleted)
            {
                cancellation = null;
                worker = null;
                draining = null;
            }
        }
    }

    private static async Task DrainWorkerAsync(CancellationTokenSource? source, Task? ownedWorker)
    {
        Exception? cancellationError = null;
        try
        {
            if (source is not null)
            {
                try { await source.CancelAsync().ConfigureAwait(false); }
                catch (Exception error) { cancellationError = error; }
            }
            if (ownedWorker is not null) await ownedWorker.ConfigureAwait(false);
            if (cancellationError is not null) throw new InvalidOperationException("A session cancellation callback failed.", cancellationError);
        }
        finally { source?.Dispose(); }
    }

    private async Task RunAsync(CancellationToken token)
    {
        var delay = initialDelay;
        int attempts = 0;
        Guid attemptId = Guid.Empty;
        long started = clock.GetTimestamp();
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                attemptId = Guid.NewGuid();
                started = clock.GetTimestamp();
                Publish(P2PSupervisorState.Connecting);
                PublishDiagnostic(attemptId, P2PDiagnosticStage.AttemptStarted, TimeSpan.Zero);
                var result = await runner(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (result == P2PSessionResult.Complete)
                {
                    PublishDiagnostic(attemptId, P2PDiagnosticStage.AttemptCompleted, clock.GetElapsedTime(started));
                    Publish(P2PSupervisorState.Completed);
                    return;
                }
                if (result != P2PSessionResult.Retry) throw new InvalidOperationException("Invalid session result.");
                attempts = attempts == int.MaxValue ? int.MaxValue : attempts + 1;
                TimeSpan selected = retryDelay?.Invoke(attempts, delay) ?? delay;
                token.ThrowIfCancellationRequested();
                if (selected <= TimeSpan.Zero || selected > TimeSpan.FromDays(1))
                    throw new InvalidOperationException("The host retry delay is outside its allowed bound.");
                PublishDiagnostic(attemptId, P2PDiagnosticStage.RetryScheduled, clock.GetElapsedTime(started));
                Publish(P2PSupervisorState.WaitingToRetry);
                await Task.Delay(selected, clock, token).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(maximumDelay.Ticks, delay.Ticks * 2));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            PublishDiagnostic(attemptId, P2PDiagnosticStage.AttemptFailed, clock.GetElapsedTime(started));
            if (strictCleanup || error is P2PCleanupException) uncertain = true;
            if (!stopTimedOut) Publish(P2PSupervisorState.Failed, error);
        }
    }

    private void PublishDiagnostic(Guid attemptId, P2PDiagnosticStage stage, TimeSpan duration)
    {
        var handlers = Diagnostic;
        if (handlers is null) return;
        var value = new P2PDiagnosticEvent(attemptId, stage, duration);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            foreach (EventHandler<P2PDiagnosticEvent> handler in handlers.GetInvocationList())
                try { handler(this, value); } catch { }
        });
    }

    private void Publish(P2PSupervisorState state, Exception? error = null)
    {
        P2PSupervisorSnapshot next;
        EventHandler<P2PSupervisorSnapshot>? handlers;
        lock (stateGate)
        {
            if (stopTimedOut && (state != P2PSupervisorState.Failed || error is not TimeoutException)) return;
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
