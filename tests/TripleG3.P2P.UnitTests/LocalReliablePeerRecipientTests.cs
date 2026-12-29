using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TripleG3.P2P.Hubs;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class LocalReliablePeerRecipientTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly JsonTypeInfo<Payload> PayloadJson = (JsonTypeInfo<Payload>)Json.GetTypeInfo(typeof(Payload));
    private static readonly JsonTypeInfo<State> StateJson = (JsonTypeInfo<State>)Json.GetTypeInfo(typeof(State));
    private sealed record Payload(int Amount);
    private sealed record State(int Total);
    private sealed class LossyPayload
    {
        public int Amount { get; }
        public LossyPayload() { }
        public LossyPayload(int amount) => Amount = amount;
    }
    private sealed class LossyState
    {
        public int Total { get; }
        public LossyState() { }
        public LossyState(int total) => Total = total;
    }
    private static State Add(State state, Payload value) => new(state.Total + value.Amount);
    private static readonly Guid Hub = Guid.NewGuid(), Sender = Guid.NewGuid(), Recipient = Guid.NewGuid();
    private static ReliablePeerLink Link(long epoch = 1) => new(Hub, epoch, Sender, Recipient, Guid.NewGuid());
    private static ReliableDeliveryKey Key(Payload value, Guid? id = null, long epoch = 1) => new(Hub, epoch, Sender, Recipient, id ?? Guid.NewGuid(), "test", Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, PayloadJson))));
    private static string NewDirectory()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "LocalRecipientTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
    private static Task<LocalReliablePeerRecipient<Payload, State, string>> Create(string path, Fence fence) =>
        LocalReliablePeerRecipient<Payload, State, string>.CreateNewAsync(path, fence, "test", PayloadJson, StateJson, Add, Hub, Recipient, new(0));
    private static Task<LocalReliablePeerRecipient<Payload, State, string>> Open(string path, Fence fence) =>
        LocalReliablePeerRecipient<Payload, State, string>.OpenAsync(path, fence, "test", PayloadJson, StateJson, Add);
    private static Task<ReliableDeliveryReceipt?> Apply(LocalReliablePeerRecipient<Payload, State, string> store, ReliablePeerLink link, ReliableDeliveryKey key, Payload value, CancellationToken ct = default) =>
        store.ExecuteDestinationAsync(link, key, false, async token => await store.ApplyAsync(key, value, token), ct);
    private static Task<ReliableDeliveryReceipt?> Query(LocalReliablePeerRecipient<Payload, State, string> store, ReliablePeerLink link, ReliableDeliveryKey key, CancellationToken ct = default) =>
        store.ExecuteDestinationAsync(link, key, true, token => store.QueryAsync(key, token), ct);

    [Fact]
    public async Task CommitDuplicateQueryReopenAndConflict()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var fence = new Fence(); var link = Link(); var value = new Payload(4); var key = Key(value);
            await using (var store = await Create(path, fence))
            {
                Assert.Null(await Query(store, link, key));
                var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Apply(store, link, key, value)));
                Assert.All(results, r => Assert.Equal(key, r!.Key));
                Assert.Equal(4, (await store.ReadStateAsync(link, key)).Total);
                await Assert.ThrowsAsync<InvalidDataException>(() => Apply(store, link, Key(new(9), key.DeliveryId), new(9)));
                await Assert.ThrowsAsync<InvalidDataException>(() => Apply(store, link, key, new(9)));
                var other = key with { HubId = Guid.NewGuid() };
                await Assert.ThrowsAsync<InvalidDataException>(() => Query(store, link with { HubId = other.HubId }, other));
                var otherRecipient = key with { RecipientDeviceId = Guid.NewGuid() };
                await Assert.ThrowsAsync<InvalidDataException>(() => Query(store, link with { RecipientDeviceId = otherRecipient.RecipientDeviceId }, otherRecipient));
            }
            Assert.True(File.Exists(path));
            await using var reopened = await Open(path, fence);
            Assert.Equal(key, (await Query(reopened, Link(2), key))!.Key);
            Assert.Equal(4, (await reopened.ReadStateAsync(Link(2), key)).Total);
            await Assert.ThrowsAsync<InvalidDataException>(() => Apply(reopened, Link(2), key, value));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task TypedRecipientPathVerifiesOriginalWireDigest()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var link = Link(); var value = new Payload(8); var key = Key(value);
            await using var store = await Create(path, new Fence());
            var payload = JsonSerializer.SerializeToUtf8Bytes(value, PayloadJson);
            var receipt = await store.ExecuteDestinationAsync(link, key, false, async ct =>
                await ReliableConnectedDeviceRecipient.ApplyAsync(new(key, payload), Hub, 1, Sender, Recipient, "test", PayloadJson, store, ct), default);
            Assert.Equal(key, receipt!.Key);
            var noncanonical = System.Text.Encoding.UTF8.GetBytes("{ \"amount\": 8 }");
            var noncanonicalKey = key with { DeliveryId = Guid.NewGuid(), Sha256 = Convert.ToHexString(SHA256.HashData(noncanonical)) };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.ExecuteDestinationAsync(link, noncanonicalKey, false, async ct =>
                await ReliableConnectedDeviceRecipient.ApplyAsync(new(noncanonicalKey, noncanonical), Hub, 1, Sender, Recipient, "test", PayloadJson, store, ct), default));
            Assert.Null(await Query(store, link, noncanonicalKey));
            Assert.Equal(8, (await store.ReadStateAsync(link, key)).Total);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task LossyPayloadIsRejectedBeforeTransitionWithoutReceipt()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var payloadJson = (JsonTypeInfo<LossyPayload>)Json.GetTypeInfo(typeof(LossyPayload));
            var value = new LossyPayload(7); var bytes = JsonSerializer.SerializeToUtf8Bytes(value, payloadJson);
            var key = Key(new(0)) with { Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
            var link = Link(); int calls = 0;
            await using (var store = await LocalReliablePeerRecipient<LossyPayload, State, string>.CreateNewAsync(path, new Fence(), "test", payloadJson, StateJson,
                (state, payload) => { calls++; return new(state.Total + payload.Amount); }, Hub, Recipient, new(0)))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => store.ExecuteDestinationAsync(link, key, false,
                    async ct => await store.ApplyAsync(key, value, ct), default));
                Assert.Equal(0, calls);
                Assert.Null(await store.ExecuteDestinationAsync(link, key, true, ct => store.QueryAsync(key, ct), default));
                Assert.Equal(0, (await store.ReadStateAsync(link, key)).Total);
            }
            await using var reopened = await LocalReliablePeerRecipient<LossyPayload, State, string>.OpenAsync(path, new Fence(), "test", payloadJson, StateJson,
                (state, payload) => new(state.Total + payload.Amount));
            Assert.Null(await reopened.ExecuteDestinationAsync(link, key, true, ct => reopened.QueryAsync(key, ct), default));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task LossyInitialStateLeavesReservationWithoutStore()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var json = (JsonTypeInfo<LossyState>)Json.GetTypeInfo(typeof(LossyState));
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalReliablePeerRecipient<Payload, LossyState, string>.CreateNewAsync(path, new Fence(), "test", PayloadJson, json,
                (state, _) => state, Hub, Recipient, new(4)));
            Assert.True(File.Exists(path));
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalReliablePeerRecipient<Payload, LossyState, string>.OpenAsync(path, new Fence(), "test", PayloadJson, json,
                (state, _) => state));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task LossyTransitionStateIsRejectedWithoutReceiptOrStateChange()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var json = (JsonTypeInfo<LossyState>)Json.GetTypeInfo(typeof(LossyState));
            var key = Key(new(4)); var link = Link();
            Func<LossyState, Payload, LossyState> transition = (state, payload) => new(state.Total + payload.Amount);
            await using (var store = await LocalReliablePeerRecipient<Payload, LossyState, string>.CreateNewAsync(path, new Fence(), "test", PayloadJson, json,
                transition, Hub, Recipient, new(0)))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => store.ExecuteDestinationAsync(link, key, false,
                    async ct => await store.ApplyAsync(key, new(4), ct), default));
                Assert.Null(await store.ExecuteDestinationAsync(link, key, true, ct => store.QueryAsync(key, ct), default));
                Assert.Equal(0, (await store.ReadStateAsync(link, key)).Total);
            }
            await using var reopened = await LocalReliablePeerRecipient<Payload, LossyState, string>.OpenAsync(path, new Fence(), "test", PayloadJson, json, transition);
            Assert.Null(await reopened.ExecuteDestinationAsync(link, key, true, ct => reopened.QueryAsync(key, ct), default));
            Assert.Equal(0, (await reopened.ReadStateAsync(link, key)).Total);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task OpenRejectsLossyChangedStateContractAndReleasesOwnership()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var link = Link(); var key = Key(new(4)); var fence = new Fence();
            await using (var store = await Create(path, fence))
                Assert.NotNull(await Apply(store, link, key, new(4)));
            byte[] original = await File.ReadAllBytesAsync(path);
            var lossyJson = (JsonTypeInfo<LossyState>)Json.GetTypeInfo(typeof(LossyState));
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalReliablePeerRecipient<Payload, LossyState, string>.OpenAsync(
                path, fence, "test", PayloadJson, lossyJson, (state, _) => state));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            await using var reopened = await Open(path, fence);
            Assert.Equal(key, (await Query(reopened, link, key))!.Key);
            Assert.Equal(4, (await reopened.ReadStateAsync(link, key)).Total);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task LeaseBlocksReplacementAndDisposeDrainsCallback()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var fence = new Fence(); var link = Link(); var key = Key(new(1)); var store = await Create(path, fence);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = store.ExecuteDestinationAsync(link, key, false, async ct =>
            {
                entered.SetResult(); await proceed.Task; return await store.ApplyAsync(key, new(1), ct);
            }, default);
            await entered.Task;
            var replace = fence.ReplaceAsync();
            var dispose = store.DisposeAsync().AsTask();
            Assert.False(replace.IsCompleted); Assert.False(dispose.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open(path, new Fence()));
            proceed.SetResult();
            Assert.NotNull(await operation); await replace; await dispose;
            await using var reopened = await Open(path, new Fence());
            Assert.NotNull(await Query(reopened, link, key));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task RevocationWaitsForAdmittedWorkAndRejectsLaterOperations()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var fence = new RevocationFence(); var link = Link(); var key = Key(new(1));
            await using var store = await LocalReliablePeerRecipient<Payload, State, string>.CreateNewAsync(path, fence, "test", PayloadJson, StateJson, Add, Hub, Recipient, new(0));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var apply = store.ExecuteDestinationAsync(link, key, false, async ct =>
            {
                entered.SetResult(); await proceed.Task; return await store.ApplyAsync(key, new(1), ct);
            }, default);
            await entered.Task;
            var revoke = fence.RevokeAsync();
            Assert.False(revoke.IsCompleted);
            proceed.SetResult();
            Assert.NotNull(await apply); await revoke;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Query(store, link, key));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task CancelledAndMismatchedCallbacksDoNotProduceReceipts()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var fence = new Fence(); var link = Link(); var key = Key(new(2));
            await using var store = await Create(path, fence);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApplyAsync(key, new(2), default));
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Apply(store, link, key, new(2), cancel.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ExecuteDestinationAsync(link, key, false, _ => Task.FromResult<ReliableDeliveryReceipt?>(new(key)), default));
            Assert.Null(await Query(store, link, key));
            Assert.Equal(0, (await store.ReadStateAsync(link, key)).Total);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task MissingAndTruncatedStoresFailClosedAndCreateNeverOverwrites()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var fence = new Fence();
            await Assert.ThrowsAsync<FileNotFoundException>(() => Open(path, fence));
            await using (var store = await Create(path, fence))
                await Assert.ThrowsAsync<InvalidOperationException>(() => Open(path, fence));
            byte[] original = await File.ReadAllBytesAsync(path);
            await Assert.ThrowsAsync<IOException>(() => Create(path, fence));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Empty(Directory.GetFiles(dir, "*.pending"));
            await File.WriteAllTextAsync(path, "{");
            await Assert.ThrowsAsync<JsonException>(() => Open(path, fence));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task FailedReplacementFencesOwnerAndReopenReconciles()
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var fence = new Fence(); var link = Link(); var key = Key(new(3));
            await using (var store = await Create(path, fence))
            {
                await using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var error = await Record.ExceptionAsync(() => Apply(store, link, key, new(3)));
                    Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
                }
                await Assert.ThrowsAsync<InvalidOperationException>(() => Query(store, link, key));
                Assert.Empty(Directory.GetFiles(dir, "*.pending"));
            }
            await using var reopened = await Open(path, fence);
            Assert.Null(await Query(reopened, link, key));
            Assert.Equal(0, (await reopened.ReadStateAsync(link, key)).Total);
            Assert.NotNull(await Apply(reopened, link, key, new(3)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task InterruptedInitializationLeavesFailClosedReservation()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var large = new string('x', 4 * 1024 * 1024);
            var json = (JsonTypeInfo<string>)Json.GetTypeInfo(typeof(string));
            await Assert.ThrowsAsync<InvalidOperationException>(() => LocalReliablePeerRecipient<Payload, string, string>.CreateNewAsync(
                path, new Fence(), "test", PayloadJson, json, (state, _) => state, Hub, Recipient, large));
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(dir, "*.pending"));
            await Assert.ThrowsAsync<InvalidDataException>(() => LocalReliablePeerRecipient<Payload, string, string>.OpenAsync(
                path, new Fence(), "test", PayloadJson, json, (state, _) => state));
            await Assert.ThrowsAsync<IOException>(() => Create(path, new Fence()));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task FileCapacityRejectsWithoutCommitting()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var fence = new Fence(); var link = Link(); var key = Key(new(1));
            var stateJson = (JsonTypeInfo<string>)Json.GetTypeInfo(typeof(string));
            await using var store = await LocalReliablePeerRecipient<Payload, string, string>.CreateNewAsync(path, fence, "test", PayloadJson, stateJson,
                (_, _) => new string('x', 4 * 1024 * 1024), Hub, Recipient, "initial");
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ExecuteDestinationAsync(link, key, false,
                async ct => await store.ApplyAsync(key, new(1), ct), default));
            Assert.Null(await store.ExecuteDestinationAsync(link, key, true, ct => store.QueryAsync(key, ct), default));
            Assert.Equal("initial", await store.ReadStateAsync(link, key));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task LeaseReleaseFailureMakesCommittedResultUncertainAndRetainsOwnership()
    {
        string dir = NewDirectory(), path = Path.Combine(dir, "recipient.json");
        try
        {
            var key = Key(new(5)); var link = Link();
            var store = await LocalReliablePeerRecipient<Payload, State, string>.CreateNewAsync(path, new FailingFence(), "test", PayloadJson, StateJson, Add, Hub, Recipient, new(0));
            await Assert.ThrowsAsync<IOException>(() => Apply(store, link, key, new(5)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Query(store, link, key));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.DisposeAsync().AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open(path, new Fence()));
            Assert.True(File.Exists(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class FailingFence : ILocalReliableDestinationFence
    {
        public ValueTask<IAsyncDisposable> AcquireAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IAsyncDisposable>(new FailingLease());
        private sealed class FailingLease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.FromException(new IOException("Release failed"));
        }
    }

    private sealed class RevocationFence : ILocalReliableDestinationFence
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private bool revoked;
        public async ValueTask<IAsyncDisposable> AcquireAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            if (revoked) { gate.Release(); throw new InvalidOperationException("Revoked"); }
            return new Lease(gate);
        }
        public async Task RevokeAsync() { await gate.WaitAsync(); revoked = true; gate.Release(); }
        private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Fence : ILocalReliableDestinationFence
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        public async ValueTask<IAsyncDisposable> AcquireAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken); return new Lease(gate);
        }
        public async Task ReplaceAsync() { await gate.WaitAsync(); gate.Release(); }
        private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; }
        }
    }
}
