using Microsoft.Maui.Networking;
using TripleG3.P2P.Maui;
using Xunit;

namespace TripleG3.P2P.Maui.Tests;

public class MauiNetworkChangeHintsTests
{
    [Fact]
    public async Task HintsAreDataFreeAndNeverStartAnOperation()
    {
        var source = new FakeConnectivity();
        var attempts = 0;
        await using var supervisor = new P2PSessionSupervisor(_ =>
        {
            attempts++;
            return Task.FromResult(P2PSessionResult.Complete);
        });
        using var hints = new MauiNetworkChangeHints(source);
        IP2PNetworkChangeHints neutral = hints;
        var calls = 0;
        neutral.Changed += (sender, args) =>
        {
            Assert.Same(hints, sender);
            Assert.Same(EventArgs.Empty, args);
            calls++;
        };

        source.Raise(NetworkAccess.None, ConnectionProfile.WiFi);
        source.Raise(NetworkAccess.Internet, ConnectionProfile.Cellular);

        Assert.Equal(2, calls);
        Assert.Equal(0, attempts);
        Assert.Equal(P2PSupervisorState.Stopped, supervisor.Snapshot.State);
    }

    [Fact]
    public void SubscriptionAndDisposalDetachSourceAndIgnoreLateEvents()
    {
        var source = new FakeConnectivity();
        var hints = new MauiNetworkChangeHints(source);
        int calls = 0;
        EventHandler handler = (_, _) => calls++;
        Assert.Equal(0, source.SubscriberCount);
        hints.Changed += handler;
        hints.Changed += handler;
        Assert.Equal(1, source.SubscriberCount);
        source.Raise(NetworkAccess.Local, ConnectionProfile.WiFi);
        Assert.Equal(2, calls);
        hints.Changed -= handler;
        Assert.Equal(1, source.SubscriberCount);
        hints.Changed -= handler;
        Assert.Equal(0, source.SubscriberCount);
        source.Raise(NetworkAccess.Internet, ConnectionProfile.Ethernet);
        Assert.Equal(2, calls);

        hints.Changed += handler;
        var late = source.Capture();
        hints.Dispose();
        hints.Dispose();
        Assert.Equal(0, source.SubscriberCount);
        late?.Invoke(source, new ConnectivityChangedEventArgs(NetworkAccess.Internet, new[] { ConnectionProfile.WiFi }));
        Assert.Equal(2, calls);
        Assert.Throws<ObjectDisposedException>(() => hints.Changed += handler);
        hints.Changed -= handler;
    }

    private sealed class FakeConnectivity : IConnectivity
    {
        private EventHandler<ConnectivityChangedEventArgs>? handlers;
        public IEnumerable<ConnectionProfile> ConnectionProfiles => [];
        public NetworkAccess NetworkAccess => NetworkAccess.Unknown;
        public int SubscriberCount => handlers?.GetInvocationList().Length ?? 0;
        public event EventHandler<ConnectivityChangedEventArgs> ConnectivityChanged
        {
            add => handlers += value;
            remove => handlers -= value;
        }

        public EventHandler<ConnectivityChangedEventArgs>? Capture() => handlers;
        public void Raise(NetworkAccess access, ConnectionProfile profile) =>
            handlers?.Invoke(this, new ConnectivityChangedEventArgs(access, new[] { profile }));
    }
}
