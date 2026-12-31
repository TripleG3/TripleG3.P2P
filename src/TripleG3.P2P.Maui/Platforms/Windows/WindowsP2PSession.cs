#if WINDOWS
using Microsoft.Win32;

namespace TripleG3.P2P.Maui.Platforms.Windows;

/// <summary>An explicitly started, process-owned Windows P2P operation.</summary>
/// <remarks>Window visibility does not stop the operation. This does not keep the process or device awake.</remarks>
public sealed class WindowsP2PSession : IAsyncDisposable
{
    private readonly P2PSessionSupervisor supervisor;
    private readonly object gate = new();
    private Task pending = Task.CompletedTask;
    private Task? disposal;
    private Exception? lastError;
    private bool stopped;
    private bool systemAvailable = true;

    private WindowsP2PSession(P2PSessionSupervisor supervisor) => this.supervisor = supervisor;

    public P2PSupervisorSnapshot Snapshot => supervisor.Snapshot;
    public Exception? LastError { get { lock (gate) return lastError; } }
    public bool IsSystemAvailable { get { lock (gate) return systemAvailable; } }
    public event EventHandler<Exception>? Error;
    public event EventHandler<P2PSupervisorSnapshot>? StateChanged
    {
        add => supervisor.StateChanged += value;
        remove => supervisor.StateChanged -= value;
    }

    /// <summary>Starts a user-requested operation and subscribes to Windows suspend and resume notifications.</summary>
    public static async Task<WindowsP2PSession> StartAsync(
        Func<CancellationToken, Task<P2PSessionResult>> runner,
        TimeSpan? initialRetryDelay = null, TimeSpan? maximumRetryDelay = null,
        CancellationToken cancellationToken = default)
    {
        var supervisor = new P2PSessionSupervisor(runner, continueInBackground: true, initialRetryDelay, maximumRetryDelay);
        var session = new WindowsP2PSession(supervisor);
        try
        {
            SystemEvents.PowerModeChanged += session.OnPowerModeChanged;
            await supervisor.StartAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode is not (PowerModes.Suspend or PowerModes.Resume)) return;
        QueuePowerTransition(args.Mode == PowerModes.Resume);
    }

    internal void QueuePowerTransition(bool available)
    {
        lock (gate)
        {
            if (stopped) return;
            if (systemAvailable == available) return;
            systemAvailable = available;
            pending = pending.ContinueWith(_ => ApplyPowerAsync(available), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }
    }

    private async Task ApplyPowerAsync(bool available)
    {
        try
        {
            Task transition;
            lock (gate)
            {
                if (stopped) return;
                transition = supervisor.SetSystemAvailableAsync(available);
            }
            await transition.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (gate) lastError = error;
            var handlers = Error;
            if (handlers is null) return;
            foreach (EventHandler<Exception> handler in handlers.GetInvocationList())
                try { handler(this, error); } catch { }
        }
    }

    /// <summary>Waits for power events queued before this call.</summary>
    public Task WhenIdleAsync() { lock (gate) return pending; }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is null)
            {
                stopped = true;
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                disposal = DisposeCoreAsync(pending);
            }
            return new ValueTask(disposal);
        }
    }

    private async Task DisposeCoreAsync(Task queued)
    {
        await Task.Yield();
        try { await queued.ConfigureAwait(false); }
        finally { await supervisor.DisposeAsync().ConfigureAwait(false); }
    }
}
#endif
