using Microsoft.Maui.Controls;

namespace TripleG3.P2P.Maui;

/// <summary>Projects the visibility of explicitly attached windows onto one application-scoped supervisor.</summary>
public sealed class P2PWindowLifecycle : IAsyncDisposable
{
    private readonly P2PSessionSupervisor supervisor;
    private readonly object gate = new();
    private readonly Dictionary<Window, bool> windows = [];
    private Task pending = Task.CompletedTask;
    private bool disposed;
    private Exception? lastError;

    public P2PWindowLifecycle(P2PSessionSupervisor supervisor) => this.supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));

    public event EventHandler<Exception>? Error;
    public Exception? LastError { get { lock (gate) return lastError; } }

    /// <summary>Attach on the UI thread when creating each window, before its lifecycle events fire.</summary>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!windows.TryAdd(window, true)) return;
            window.Stopped += OnStopped;
            window.Resumed += OnResumed;
            window.Destroying += OnDestroying;
            QueueVisibility();
        }
    }

    /// <summary>Detach on the UI thread if the window will no longer be tracked.</summary>
    public void Detach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (gate)
        {
            if (!windows.Remove(window)) return;
            Unsubscribe(window);
            QueueVisibility();
        }
    }

    private void OnStopped(object? sender, EventArgs e) => SetVisible(sender, false);
    private void OnResumed(object? sender, EventArgs e) => SetVisible(sender, true);
    private void OnDestroying(object? sender, EventArgs e)
    {
        if (sender is Window window) Detach(window);
    }

    private void SetVisible(object? sender, bool visible)
    {
        lock (gate)
        {
            if (disposed || sender is not Window window || !windows.ContainsKey(window)) return;
            windows[window] = visible;
            QueueVisibility();
        }
    }

    private void QueueVisibility()
    {
        bool visible = windows.Values.Any(value => value);
        pending = pending.ContinueWith(_ => ApplyAsync(visible), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private async Task ApplyAsync(bool visible)
    {
        try { await supervisor.SetForegroundAsync(visible).ConfigureAwait(false); }
        catch (Exception error)
        {
            lock (gate) lastError = error;
            var handlers = Error;
            if (handlers is null) return;
            foreach (EventHandler<Exception> handler in handlers.GetInvocationList())
                try { handler(this, error); } catch { }
        }
    }

    /// <summary>Waits for lifecycle changes queued before this call.</summary>
    public Task WhenIdleAsync() { lock (gate) return pending; }

    public async ValueTask DisposeAsync()
    {
        Task remaining;
        lock (gate)
        {
            if (disposed) { remaining = pending; }
            else
            {
                disposed = true;
                foreach (var window in windows.Keys) Unsubscribe(window);
                windows.Clear();
                remaining = pending;
            }
        }
        await remaining.ConfigureAwait(false);
    }

    private void Unsubscribe(Window window)
    {
        window.Stopped -= OnStopped;
        window.Resumed -= OnResumed;
        window.Destroying -= OnDestroying;
    }
}
