using Microsoft.Maui.Networking;

namespace TripleG3.P2P.Maui;

/// <summary>
/// Converts MAUI connectivity changes to data-free, advisory hints. It does not start,
/// stop, or retry sessions and does not infer peer reachability or internet availability.
/// </summary>
/// <remarks>
/// Subscribe explicitly and dispose when no longer needed. MAUI may coalesce changes or
/// omit interface changes that do not affect its reported access/profile. Callbacks run
/// on the source's event thread; a callback already in flight may finish after disposal.
/// Android hosts must provide the network-state permission required by MAUI.
/// </remarks>
public sealed class MauiNetworkChangeHints : IP2PNetworkChangeHints, IDisposable
{
    private readonly IConnectivity connectivity;
    private readonly object gate = new();
    private EventHandler? changed;
    private bool disposed;

    public MauiNetworkChangeHints() : this(Connectivity.Current) { }

    public MauiNetworkChangeHints(IConnectivity connectivity) =>
        this.connectivity = connectivity ?? throw new ArgumentNullException(nameof(connectivity));

    public event EventHandler? Changed
    {
        add
        {
            if (value is null) return;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (changed is null) connectivity.ConnectivityChanged += OnConnectivityChanged;
                changed += value;
            }
        }
        remove
        {
            if (value is null) return;
            lock (gate)
            {
                if (disposed || changed is null) return;
                changed -= value;
                if (changed is null) connectivity.ConnectivityChanged -= OnConnectivityChanged;
            }
        }
    }

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
    {
        EventHandler? handlers;
        lock (gate) handlers = disposed ? null : changed;
        handlers?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (changed is not null) connectivity.ConnectivityChanged -= OnConnectivityChanged;
            changed = null;
        }
    }
}
