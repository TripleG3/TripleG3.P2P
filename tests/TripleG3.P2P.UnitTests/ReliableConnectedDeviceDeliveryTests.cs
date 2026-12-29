using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TripleG3.P2P.Hubs;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class ReliableConnectedDeviceDeliveryTests
{
    private static readonly JsonTypeInfo<Message> Contract = (JsonTypeInfo<Message>)new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() }.GetTypeInfo(typeof(Message));
    private sealed record Message(string Text);

    [Fact]
    public async Task BroadcastNeedsExactDurableReceiptAndReconnectCanReconcile()
    {
        using var f = new Fixture();
        var keys = await f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message("hello"), Contract);
        Assert.Equal(2, keys.Count);
        Assert.Equal(ReliableDeliveryAttempt.Uncertain, await f.Owner.AttemptAsync(f.Sender, f.Key(f.First.DeviceId), false));
        Assert.Equal(2, f.Ledger.Pending.Count);
        f.Hub.Disconnect(f.First);
        Assert.Equal(ReliableDeliveryAttempt.Stale, await f.Owner.AttemptAsync(f.Sender, f.Key(f.First.DeviceId), true));
        f.First = new(f.First.DeviceId, Guid.NewGuid());
        f.Hub.Connect(f.First, "first", "reconnected");
        f.Transport.Receipt = new(keys.Single(k => k.RecipientDeviceId == f.First.DeviceId));
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await f.Owner.AttemptAsync(f.Sender, f.Key(f.First.DeviceId), true));
        Assert.Single(f.Ledger.Pending);
        Assert.Equal(1, f.Transport.Sends);
    }

    [Fact]
    public async Task DirectDeliveryJournalsOnlyTheSelectedRecipient()
    {
        using var f = new Fixture();
        var key = await f.Owner.CreateToAsync(f.Sender, f.First.DeviceId, f.Id, "message.v1", new Message("direct"), Contract);
        Assert.Equal(f.First.DeviceId, key.RecipientDeviceId);
        Assert.Single(f.Ledger.Pending);
        f.Transport.Receipt = new(key);
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await f.Owner.AttemptAsync(f.Sender, f.Key(f.First.DeviceId), false));
        Assert.Empty(f.Ledger.Pending);
    }

    [Fact]
    public async Task WrongReceiptAndRevocationNeverAcknowledge()
    {
        using var f = new Fixture();
        var key = (await f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message("x"), Contract))[0];
        f.Transport.Receipt = new(key with { Sha256 = new string('0', 64) });
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Owner.AttemptAsync(f.Sender, key, false));
        Assert.Equal(2, f.Ledger.Pending.Count);
        f.Transport.Receipt = new(key);
        f.Transport.OnSend = () => f.Hub.Disconnect(new(key.RecipientDeviceId, f.Hub.GetConnectedDevices().Single(d => d.DeviceId == key.RecipientDeviceId).ConnectionId));
        Assert.Equal(ReliableDeliveryAttempt.Uncertain, await f.Owner.AttemptAsync(f.Sender, key, false));
        Assert.Equal(2, f.Ledger.Pending.Count);
    }

    [Fact]
    public async Task UncertainLedgerCommitFencesOwnerAndDoesNotRetry()
    {
        using var f = new Fixture();
        f.Ledger.FailAfterCreate = true;
        await Assert.ThrowsAsync<IOException>(() => f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message("x"), Contract));
        Assert.Equal(2, f.Ledger.Pending.Count);
        var key = f.Key(f.First.DeviceId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Owner.AttemptAsync(f.Sender, key, true));
        var replacement = new ReliableConnectedDeviceDelivery<string, string, string>(f.Hub, f.Lease with { Host = f.Lease.Host with { Epoch = 2 } }, f.Ledger, f.Transport);
        Assert.Equal(ReliableDeliveryAttempt.Pending, await replacement.AttemptAsync(f.Sender, key, true));
        Assert.Equal(0, f.Transport.Sends);
        Assert.Equal(1, f.Transport.Queries);
    }

    [Fact]
    public async Task OldEpochCannotResendButCanQueryExactReceiptUnderNewLease()
    {
        using var f = new Fixture();
        var key = (await f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message("x"), Contract)).Single(k => k.RecipientDeviceId == f.First.DeviceId);
        var newSender = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        f.Hub.Connect(newSender, "replacement", "replacement");
        var replacement = new ReliableConnectedDeviceDelivery<string, string, string>(f.Hub, f.Lease with { Host = f.Lease.Host with { Epoch = 2, DeviceId = newSender.DeviceId } }, f.Ledger, f.Transport);
        Assert.Equal(ReliableDeliveryAttempt.Stale, await replacement.AttemptAsync(newSender, key, false));
        f.Transport.Receipt = new(key);
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await replacement.AttemptAsync(newSender, key, true));
        Assert.Equal(0, f.Transport.Sends);
    }

    [Fact]
    public async Task RecipientVerifiesIdentityDigestEpochAndDeduplicatesThroughHostTransaction()
    {
        using var f = new Fixture();
        var key = (await f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message("x"), Contract)).Single(k => k.RecipientDeviceId == f.First.DeviceId);
        var envelope = f.Ledger.Pending[(f.Id, f.First.DeviceId)];
        var receiver = new Receiver();
        async Task<ReliableDeliveryReceipt> Apply(ReliableDeliveryEnvelope e, long epoch, Guid sender) => await ReliableConnectedDeviceRecipient.ApplyAsync(e, key.HubId, epoch, sender, key.RecipientDeviceId, key.Contract, Contract, receiver);
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply(envelope, 2, key.SenderDeviceId));
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply(envelope, 1, Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply(envelope with { Payload = [1] }, 1, key.SenderDeviceId));
        Assert.Equal(key, (await Apply(envelope, 1, key.SenderDeviceId)).Key);
        Assert.Equal(key, (await Apply(envelope, 1, key.SenderDeviceId)).Key);
        Assert.Equal(1, receiver.Applied);
    }

    [Fact]
    public async Task OversizedPayloadAndConcurrentOperationAreRejected()
    {
        using var f = new Fixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message(new string('x', 4096)), Contract));
        await f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message("x"), Contract);
        var blocked = new TaskCompletionSource<ReliableDeliveryReceipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Transport.Blocked = blocked.Task;
        Task<ReliableDeliveryAttempt> pending = f.Owner.AttemptAsync(f.Sender, f.Key(f.First.DeviceId), false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Owner.AttemptAsync(f.Sender, f.Key(f.First.DeviceId), false));
        blocked.SetResult(null);
        Assert.Equal(ReliableDeliveryAttempt.Uncertain, await pending);
    }

    [Fact]
    public async Task LostAcknowledgementResponseFencesUntilNewOwnerReconciles()
    {
        using var f = new Fixture();
        var key = (await f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message("x"), Contract)).Single(k => k.RecipientDeviceId == f.First.DeviceId);
        f.Transport.Receipt = new(key);
        f.Ledger.FailAfterAcknowledge = true;
        await Assert.ThrowsAsync<IOException>(() => f.Owner.AttemptAsync(f.Sender, key, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Owner.AttemptAsync(f.Sender, key, true));
        Assert.False(f.Ledger.Pending.ContainsKey((f.Id, f.First.DeviceId)));
        Assert.Single(f.Ledger.Pending);
        var replacement = new ReliableConnectedDeviceDelivery<string, string, string>(f.Hub, f.Lease with { Host = f.Lease.Host with { Epoch = 2 } }, f.Ledger, f.Transport);
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await replacement.AttemptAsync(f.Sender, key, true));
        Assert.Equal(1, f.Transport.Sends);
        Assert.Equal(0, f.Transport.Queries);
    }

    [Fact]
    public async Task ConflictingDuplicateAndTransportFailureNeverClaimAcknowledgement()
    {
        using var f = new Fixture();
        await f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message("first"), Contract);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Owner.CreateBroadcastAsync(f.Sender, f.Id, "message.v1", new Message("different"), Contract));
        Assert.Equal(2, f.Ledger.Pending.Count);
        var replacement = new ReliableConnectedDeviceDelivery<string, string, string>(f.Hub, f.Lease, f.Ledger, f.Transport);
        f.Transport.OnSend = () => throw new IOException("connection lost");
        Assert.Equal(ReliableDeliveryAttempt.Uncertain, await replacement.AttemptAsync(f.Sender, f.Key(f.First.DeviceId), false));
        Assert.Equal(2, f.Ledger.Pending.Count);
    }

    [Fact]
    public async Task LookupDistinguishesAbsencePendingAndExactAcknowledgementWithoutSending()
    {
        using var f = new Fixture();
        var key = await f.Owner.CreateToAsync(f.Sender, f.First.DeviceId, f.Id, "message.v1", new Message("x"), Contract);
        Assert.Equal(ReliableDeliveryAttempt.NotFound, await f.Owner.AttemptAsync(f.Sender, key with { DeliveryId = Guid.NewGuid() }, true));
        Assert.Equal(ReliableDeliveryAttempt.Pending, await f.Owner.AttemptAsync(f.Sender, key, true));
        Assert.Equal(0, f.Transport.Sends);
        Assert.Equal(1, f.Transport.Queries);
        f.Transport.Receipt = new(key);
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await f.Owner.AttemptAsync(f.Sender, key, true));
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await f.Owner.AttemptAsync(f.Sender, key, false));
        Assert.Equal(0, f.Transport.Sends);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Owner.AttemptAsync(f.Sender, key with { Sha256 = new string('0', 64) }, true));
        Assert.Equal(2, f.Transport.Queries);
    }

    [Fact]
    public async Task MalformedOrMismatchedLedgerEvidenceFailsClosed()
    {
        using var f = new Fixture();
        var key = await f.Owner.CreateToAsync(f.Sender, f.First.DeviceId, f.Id, "message.v1", new Message("x"), Contract);
        f.Ledger.OverrideLookup = new(ReliableDeliveryLookupStatus.NotFound, f.Ledger.Pending[(f.Id, f.First.DeviceId)], null);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Owner.AttemptAsync(f.Sender, key, true));
        f.Ledger.OverrideLookup = new(ReliableDeliveryLookupStatus.Acknowledged, null, new(key with { Contract = "other" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Owner.AttemptAsync(f.Sender, key, true));
        f.Ledger.OverrideLookup = new(ReliableDeliveryLookupStatus.Pending, f.Ledger.Pending[(f.Id, f.First.DeviceId)], null);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Owner.AttemptAsync(f.Sender, key with { Contract = "other" }, false));
        Assert.Equal(0, f.Transport.Sends);
        Assert.Equal(0, f.Transport.Queries);
    }

    [Fact]
    public async Task RouteReplacementDuringLookupUsesOnlyNewRouteAndRevocationDuringAcknowledgementIsUncertain()
    {
        using var f = new Fixture();
        var key = await f.Owner.CreateToAsync(f.Sender, f.First.DeviceId, f.Id, "message.v1", new Message("x"), Contract);
        f.Ledger.OnLookup = () =>
        {
            f.Ledger.OnLookup = null;
            f.First = new(f.First.DeviceId, Guid.NewGuid());
            f.Hub.Connect(f.First, "first", "replacement");
        };
        f.Transport.OnSend = () => Assert.Equal(f.First.ConnectionId, f.Transport.LastRoute!.ConnectionId);
        f.Transport.Receipt = new(key);
        f.Ledger.OnAcknowledge = () => f.Hub.Disconnect(f.First);
        Assert.Equal(ReliableDeliveryAttempt.Uncertain, await f.Owner.AttemptAsync(f.Sender, key, false));
        Assert.Equal(1, f.Transport.Sends);
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await f.Owner.AttemptAsync(f.Sender, key, true));
        Assert.Equal(1, f.Transport.Sends);
    }

    [Fact]
    public async Task HubDisposalDuringSendCannotAcknowledgeOrRetry()
    {
        using var f = new Fixture();
        var key = await f.Owner.CreateToAsync(f.Sender, f.First.DeviceId, f.Id, "message.v1", new Message("x"), Contract);
        f.Transport.Receipt = new(key);
        f.Transport.OnSend = f.Hub.Dispose;
        Assert.Equal(ReliableDeliveryAttempt.Uncertain, await f.Owner.AttemptAsync(f.Sender, key, false));
        Assert.Single(f.Ledger.Pending);
        Assert.Equal(1, f.Transport.Sends);
    }

    [Fact]
    public async Task LeaseRevocationDuringLookupDoesNotReachTransport()
    {
        using var f = new Fixture();
        var key = await f.Owner.CreateToAsync(f.Sender, f.First.DeviceId, f.Id, "message.v1", new Message("x"), Contract);
        using var revoked = new CancellationTokenSource();
        var owner = new ReliableConnectedDeviceDelivery<string, string, string>(f.Hub, f.Lease with { RevocationToken = revoked.Token }, f.Ledger, f.Transport);
        f.Ledger.OnLookup = revoked.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner.AttemptAsync(f.Sender, key, false));
        Assert.Equal(0, f.Transport.Sends);
        Assert.Equal(0, f.Transport.Queries);
    }

    private sealed class Fixture : IDisposable
    {
        public readonly ConnectedDeviceHub<string, string, string> Hub = new(Guid.NewGuid());
        public readonly DeviceConnection Sender = new(Guid.NewGuid(), Guid.NewGuid());
        public DeviceConnection First = new(Guid.NewGuid(), Guid.NewGuid());
        public readonly DeviceConnection Second = new(Guid.NewGuid(), Guid.NewGuid());
        public readonly Guid Id = Guid.NewGuid();
        public readonly Ledger Ledger = new();
        public readonly Transport Transport = new();
        public readonly ConnectedDeviceHostLease Lease;
        public readonly ReliableConnectedDeviceDelivery<string, string, string> Owner;
        public Fixture()
        {
            Hub.Connect(Sender, "sender", "sender"); Hub.Connect(First, "first", "first"); Hub.Connect(Second, "second", "second");
            Lease = new(new(Hub.Snapshot.HubId, Sender.DeviceId, 1), "credential", CancellationToken.None);
            Owner = new(Hub, Lease, Ledger, Transport);
        }
        public ReliableDeliveryKey Key(Guid recipient) => Ledger.Pending[(Id, recipient)].Key;
        public void Dispose() => Hub.Dispose();
    }

    private sealed class Ledger : IReliableConnectedDeviceLedger
    {
        public readonly Dictionary<(Guid, Guid), ReliableDeliveryEnvelope> Pending = new();
        public readonly Dictionary<(Guid, Guid), ReliableDeliveryReceipt> Acknowledged = new();
        public ReliableDeliveryLookup? OverrideLookup;
        public Action? OnLookup;
        public Action? OnAcknowledge;
        public bool FailAfterCreate;
        public bool FailAfterAcknowledge;
        public Task CreateAsync(ConnectedDeviceHostLease lease, IReadOnlyList<ReliableDeliveryEnvelope> envelopes, CancellationToken token)
        {
            foreach (var e in envelopes) Pending.Add((e.Key.DeliveryId, e.Key.RecipientDeviceId), e);
            if (FailAfterCreate) throw new IOException("lost commit response");
            return Task.CompletedTask;
        }
        public Task<ReliableDeliveryLookup> LookupAsync(ConnectedDeviceHostLease lease, Guid id, Guid recipient, CancellationToken token)
        {
            OnLookup?.Invoke();
            var key = (id, recipient);
            return Task.FromResult(OverrideLookup ?? (Pending.TryGetValue(key, out var envelope)
                ? new(ReliableDeliveryLookupStatus.Pending, envelope, null)
                : Acknowledged.TryGetValue(key, out var receipt)
                    ? new(ReliableDeliveryLookupStatus.Acknowledged, null, receipt)
                    : new(ReliableDeliveryLookupStatus.NotFound, null, null)));
        }
        public Task AcknowledgeAsync(ConnectedDeviceHostLease lease, ReliableDeliveryReceipt receipt, CancellationToken token)
        {
            var key = (receipt.Key.DeliveryId, receipt.Key.RecipientDeviceId);
            if (Pending[key].Key != receipt.Key) throw new InvalidDataException();
            Pending.Remove(key);
            Acknowledged.Add(key, receipt);
            OnAcknowledge?.Invoke();
            if (FailAfterAcknowledge) throw new IOException("lost acknowledgement response");
            return Task.CompletedTask;
        }
    }
    private sealed class Transport : IReliableConnectedDeviceTransport<string>
    {
        public ReliableDeliveryReceipt? Receipt;
        public int Sends;
        public int Queries;
        public Action? OnSend;
        public ConnectedDeviceRoute<string>? LastRoute;
        public Task<ReliableDeliveryReceipt?>? Blocked;
        public Task<ReliableDeliveryReceipt?> SendAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<string> route, ReliableDeliveryEnvelope envelope, CancellationToken token)
        { Sends++; LastRoute = route; OnSend?.Invoke(); return Blocked ?? Task.FromResult(Receipt); }
        public Task<ReliableDeliveryReceipt?> QueryReceiptAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<string> route, ReliableDeliveryKey key, CancellationToken token)
        { Queries++; return Task.FromResult(Receipt); }
    }
    private sealed class Receiver : IReliableConnectedDeviceReceiver<Message>
    {
        private readonly HashSet<ReliableDeliveryKey> keys = [];
        public int Applied;
        public Task<ReliableDeliveryReceipt> ApplyAsync(ReliableDeliveryKey key, Message value, CancellationToken token)
        { if (keys.Add(key)) Applied++; return Task.FromResult(new ReliableDeliveryReceipt(key)); }
    }
}
