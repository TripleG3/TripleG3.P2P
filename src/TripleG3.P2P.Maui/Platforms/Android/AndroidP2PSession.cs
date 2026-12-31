#if ANDROID
namespace TripleG3.P2P.Maui.Platforms.Android;

/// <summary>Owns a supervisor and its Android foreground service for one explicitly started operation.</summary>
public sealed class AndroidP2PSession : IAsyncDisposable
{
    private readonly AndroidForegroundLease lease;
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task serviceMonitor;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;

    private AndroidP2PSession(AndroidForegroundLease lease, P2PSessionSupervisor supervisor)
    {
        this.lease = lease;
        supervisorInstance = supervisor;
        supervisor.StateChanged += OnStateChanged;
        serviceMonitor = MonitorServiceAsync();
        if (supervisor.Snapshot.State is P2PSupervisorState.Completed or P2PSupervisorState.Failed)
            _ = EndCompletedAsync();
    }

    private readonly P2PSessionSupervisor supervisorInstance;
    public P2PSupervisorSnapshot Snapshot => supervisorInstance.Snapshot;
    public event EventHandler<P2PSupervisorSnapshot>? StateChanged
    {
        add => supervisorInstance.StateChanged += value;
        remove => supervisorInstance.StateChanged -= value;
    }

    /// <summary>Starts a user-visible operation from a focused activity; the runner owns authentication and session cleanup.</summary>
    public static async Task<AndroidP2PSession> StartAsync(
        Func<CancellationToken, Task<P2PSessionResult>> runner, string notificationTitle, string notificationText,
        TimeSpan? initialRetryDelay = null, TimeSpan? maximumRetryDelay = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runner);
        var supervisor = new P2PSessionSupervisor(runner, continueInBackground: true, initialRetryDelay, maximumRetryDelay);
        AndroidForegroundLease? lease = null;
        try
        {
            lease = await AndroidForegroundLease.StartAsync(notificationTitle, notificationText, cancellationToken).ConfigureAwait(false);
            if (lease.Stopped.IsCompleted) throw new InvalidOperationException("The foreground service stopped during startup.");
            await supervisor.StartAsync(cancellationToken).ConfigureAwait(false);
            return new AndroidP2PSession(lease, supervisor);
        }
        catch
        {
            await supervisor.DisposeAsync().ConfigureAwait(false);
            if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void OnStateChanged(object? sender, P2PSupervisorSnapshot state)
    {
        if (state.State is P2PSupervisorState.Completed or P2PSupervisorState.Failed)
            _ = EndCompletedAsync();
    }

    private async Task EndCompletedAsync()
    {
        try { await DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { ServiceError = error; }
    }

    private async Task MonitorServiceAsync()
    {
        try
        {
            var stopped = await Task.WhenAny(lease.Stopped, finished.Task).ConfigureAwait(false);
            if (stopped == lease.Stopped)
            {
                try { await lease.Stopped.ConfigureAwait(false); }
                finally
                {
                    try { await supervisorInstance.StopForServiceAsync().ConfigureAwait(false); }
                    finally { _ = EndCompletedAsync(); }
                }
            }
        }
        catch (Exception error) { ServiceError = error; }
    }

    /// <summary>Error from asynchronous service teardown, if any.</summary>
    public Exception? ServiceError { get; private set; }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            supervisorInstance.StateChanged -= OnStateChanged;
            try { await supervisorInstance.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                finished.TrySetResult();
                try { await lease.DisposeAsync().ConfigureAwait(false); }
                finally { await serviceMonitor.ConfigureAwait(false); }
            }
        }
        finally { gate.Release(); }
    }
}
#endif
