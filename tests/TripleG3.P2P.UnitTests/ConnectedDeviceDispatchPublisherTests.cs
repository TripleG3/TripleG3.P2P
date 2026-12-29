using TripleG3.P2P.Hubs;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class ConnectedDeviceDispatchPublisherTests
{
    [Fact]
    public async Task BroadcastPublishesPerRecipientAndDoesNotTreatAWriteFailureAsDelivery()
    {
        using var hub = new ConnectedDeviceHub<string, string, string>(Guid.NewGuid());
        var sender = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(sender, "sender", "sender");
        var peers = Enumerable.Range(0, 30).Select(_ => new DeviceConnection(Guid.NewGuid(), Guid.NewGuid())).ToArray();
        foreach (var peer in peers) hub.Connect(peer, "peer", peer.DeviceId.ToString());
        var dispatch = hub.Broadcast(sender, new Payload("hello"));
        Guid failed = peers[0].DeviceId;
        var seen = new List<Guid>();
        var results = await ConnectedDeviceDispatchPublisher.PublishAsync(hub, dispatch, (route, message, _) =>
        {
            Assert.Equal("hello", message.Text);
            seen.Add(route.DeviceId);
            if (route.DeviceId == failed) throw new IOException("connection failed");
            return ValueTask.CompletedTask;
        });
        Assert.Equal(30, seen.Count);
        Assert.Single(results, result => result.DeviceId == failed && result.Status == ConnectedDeviceWriteStatus.Uncertain);
        Assert.Equal(29, results.Count(result => result.Status == ConnectedDeviceWriteStatus.Written));
    }

    [Fact]
    public async Task StaleRouteIsNeverWrittenAndMidWriteRevocationIsUncertain()
    {
        using var hub = new ConnectedDeviceHub<string, string, string>(Guid.NewGuid());
        var sender = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        var target = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(sender, "sender", "sender"); hub.Connect(target, "target", "old");
        var dispatch = hub.RouteTo(sender, target.DeviceId, new Payload("data"));
        hub.Connect(new(target.DeviceId, Guid.NewGuid()), "target", "new");
        var stale = await ConnectedDeviceDispatchPublisher.PublishAsync(hub, dispatch, (_, _, _) => throw new Exception("not called"));
        Assert.Equal(ConnectedDeviceWriteStatus.Stale, Assert.Single(stale).Status);
        var current = hub.RouteTo(sender, target.DeviceId, new Payload("data"));
        var result = await ConnectedDeviceDispatchPublisher.PublishAsync(hub, current, (route, _, _) =>
        {
            hub.Disconnect(new(route.DeviceId, route.ConnectionId));
            return ValueTask.CompletedTask;
        });
        Assert.Equal(ConnectedDeviceWriteStatus.Uncertain, Assert.Single(result).Status);
    }

    [Fact]
    public async Task CancellationAfterAttemptReturnsUncertainAndUnattemptedRecipients()
    {
        using var hub = new ConnectedDeviceHub<string, string, string>(Guid.NewGuid());
        var sender = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(sender, "sender", "sender");
        for (int i = 0; i < 2; i++) hub.Connect(new(Guid.NewGuid(), Guid.NewGuid()), "peer", "route");
        using var cancel = new CancellationTokenSource();
        var results = await ConnectedDeviceDispatchPublisher.PublishAsync(hub, hub.Broadcast(sender, new Payload("data")), (_, _, _) =>
        {
            cancel.Cancel();
            throw new OperationCanceledException();
        }, cancel.Token);
        Assert.Equal(ConnectedDeviceWriteStatus.Uncertain, results[0].Status);
        Assert.Equal(ConnectedDeviceWriteStatus.NotAttempted, results[1].Status);
    }

    [Fact]
    public async Task HubDisposalPreservesPartialResultsAndSkipsRemainingWrites()
    {
        using var hub = new ConnectedDeviceHub<string, string, string>(Guid.NewGuid());
        var sender = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(sender, "sender", "sender");
        for (int i = 0; i < 2; i++) hub.Connect(new(Guid.NewGuid(), Guid.NewGuid()), "peer", "route");
        int calls = 0;
        var results = await ConnectedDeviceDispatchPublisher.PublishAsync(hub, hub.Broadcast(sender, new Payload("data")), (_, _, _) =>
        {
            calls++;
            hub.Dispose();
            return ValueTask.CompletedTask;
        });
        Assert.Equal(1, calls);
        Assert.Equal(ConnectedDeviceWriteStatus.Uncertain, results[0].Status);
        Assert.Equal(ConnectedDeviceWriteStatus.Stale, results[1].Status);
    }

    [Fact]
    public async Task InvalidDispatchRoutesAreRejectedBeforeAnyWrite()
    {
        using var hub = new ConnectedDeviceHub<string, string, string>(Guid.NewGuid());
        var sender = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        var target = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(sender, "sender", "sender"); hub.Connect(target, "target", "route");
        var dispatch = hub.RouteTo(sender, target.DeviceId, new Payload("data"));
        var invalid = dispatch with { Recipients = [dispatch.Recipients[0], dispatch.Recipients[0]] };
        int writes = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => ConnectedDeviceDispatchPublisher.PublishAsync(hub, invalid, (_, _, _) =>
        {
            writes++;
            return ValueTask.CompletedTask;
        }));
        Assert.Equal(0, writes);
    }

    private sealed record Payload(string Text);
}
