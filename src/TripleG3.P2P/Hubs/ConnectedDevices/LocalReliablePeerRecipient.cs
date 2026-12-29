using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TripleG3.P2P.Hubs;

internal static class LocalReliableRecipientOwnership
{
    internal static readonly ConcurrentDictionary<string, byte> Owners = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
}

/// <summary>Acquires a trusted, exclusive authorization lease for a destination operation.</summary>
/// <remarks>The host must authenticate the link and authorize the key, local identity and membership, and
/// hold their authority stable until disposal completes. Epoch replacement, revocation and ownership transfer
/// must first stop admissions and await every outstanding lease. A cancellation token or precheck is not a
/// lease. This contract is host-enforced and must cover all authorities capable of changing eligibility.</remarks>
public interface ILocalReliableDestinationFence
{
    ValueTask<IAsyncDisposable> AcquireAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly, CancellationToken cancellationToken);
}

/// <summary>A single-process-owned, file-backed recipient transaction and destination fence.</summary>
/// <remarks>
/// CreateNewAsync is only for a genuinely new store; it reserves the destination with an invalid marker before
/// serialization, then atomically replaces it. Recovery must use OpenAsync, which fails if missing or invalid.
/// A failed initialization can leave the marker and requires host-directed recovery, never automatic reset.
/// Reservation survival across power loss requires filesystem qualification. A valid-looking file cannot prove initialization completed before a crash; recovery must treat
/// it as authoritative only when the host can establish its provenance. Both methods must run only after
/// previous owner, process and authorization leases have drained. The host must exclusively own the canonical
/// path, its directory and all aliases for the complete lifetime, including across processes; GetFullPath
/// does not resolve links or hard-link aliases. This class cannot establish cross-process ownership. The filesystem
/// must provide atomic same-directory replacement. Flush and rename are not a claim of power-loss durability:
/// the host must qualify its filesystem and platform for the durability required by the recipient interface.
/// The state transition must be deterministic, pure, synchronous and have no external effects. State is
/// detached by serialization. Payloads must round-trip byte-for-byte through the supplied exact DTO JSON
/// contract; otherwise they are rejected. Serialized state must also round-trip byte-for-byte on creation
/// and every transition. The host must use deterministic serializers and ensure the JSON contracts preserve
/// all application-relevant semantics; byte equality cannot detect data omitted from both serializations.
/// The host must also use the same payload contract at both endpoints.
/// Each file is bound at creation to one hub, recipient and contract. The state and all receipts are
/// bounded, retained together and never pruned. A write failure permanently
/// fences this instance; dispose it only after its callbacks drain and reopen to reconcile. Dispose never
/// deletes the store. A lease disposal failure permanently retains ownership. The host must not replace this
/// owner while its operations or lease disposal are pending. Lease acquisition must either return a fully
/// owned lease or fail without retaining any host resources; disposal must complete only after release.
/// </remarks>
public sealed class LocalReliablePeerRecipient<T, TState, TRoute> : IReliablePeerFence<TRoute>, IReliableConnectedDeviceReceiver<T>, IReliablePeerReceiptLookup, IAsyncDisposable
    where T : notnull where TState : notnull where TRoute : notnull
{
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private const int MaxReceipts = 1024;
    private static readonly JsonSerializerOptions StorageJson = new(JsonSerializerDefaults.Web);
    private readonly string path;
    private readonly ILocalReliableDestinationFence fence;
    private readonly JsonTypeInfo<T> payloadJson;
    private readonly JsonTypeInfo<TState> stateJson;
    private readonly Func<TState, T, TState> transition;
    private readonly string contract;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly AsyncLocal<Context?> ambient = new();
    private Document document;
    private bool fenced;
    private bool disposed;
    private bool leaseReleaseUncertain;

    private sealed class TrackedLease(IAsyncDisposable inner, Action failed) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await inner.DisposeAsync().ConfigureAwait(false); }
            catch { failed(); throw; }
        }
    }

    private TrackedLease Track(IAsyncDisposable lease) => new(lease, () => { fenced = true; leaseReleaseUncertain = true; });

    private sealed record Document(int Version, string Contract, Guid HubId, Guid RecipientDeviceId, byte[] State, List<ReliableDeliveryKey> Receipts);
    private sealed class Context(ReliableDeliveryKey key, bool query, CancellationToken token)
    {
        internal readonly object Sync = new();
        internal readonly ReliableDeliveryKey Key = key;
        internal readonly bool Query = query;
        internal readonly CancellationToken Token = token;
        internal bool Active = true;
        internal bool Claimed;
        internal bool Misused;
        internal Task<ReliableDeliveryReceipt?>? Work;
    }

    private LocalReliablePeerRecipient(string path, ILocalReliableDestinationFence fence, string contract, JsonTypeInfo<T> payloadJson,
        JsonTypeInfo<TState> stateJson, Func<TState, T, TState> transition, Document document)
    {
        this.path = path; this.fence = fence; this.contract = contract; this.payloadJson = payloadJson;
        this.stateJson = stateJson; this.transition = transition; this.document = document;
    }

    /// <summary>Creates a new store without overwriting evidence. On failure, inspect the final path before retrying; commit may be uncertain.</summary>
    public static Task<LocalReliablePeerRecipient<T, TState, TRoute>> CreateNewAsync(string path, ILocalReliableDestinationFence fence,
        string contract, JsonTypeInfo<T> payloadJson, JsonTypeInfo<TState> stateJson, Func<TState, T, TState> transition,
        Guid hubId, Guid recipientDeviceId, TState initialState, CancellationToken cancellationToken = default) =>
        OpenCoreAsync(path, fence, contract, payloadJson, stateJson, transition, initialState, hubId, recipientDeviceId, true, cancellationToken);

    /// <summary>Opens existing evidence; a missing or malformed store fails closed.</summary>
    public static Task<LocalReliablePeerRecipient<T, TState, TRoute>> OpenAsync(string path, ILocalReliableDestinationFence fence,
        string contract, JsonTypeInfo<T> payloadJson, JsonTypeInfo<TState> stateJson, Func<TState, T, TState> transition,
        CancellationToken cancellationToken = default) =>
        OpenCoreAsync(path, fence, contract, payloadJson, stateJson, transition, default, Guid.Empty, Guid.Empty, false, cancellationToken);

    private static async Task<LocalReliablePeerRecipient<T, TState, TRoute>> OpenCoreAsync(string path, ILocalReliableDestinationFence fence,
        string contract, JsonTypeInfo<T> payloadJson, JsonTypeInfo<TState> stateJson, Func<TState, T, TState> transition,
        TState? initial, Guid hubId, Guid recipientDeviceId, bool create, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path); ArgumentNullException.ThrowIfNull(fence);
        ArgumentNullException.ThrowIfNull(payloadJson); ArgumentNullException.ThrowIfNull(stateJson); ArgumentNullException.ThrowIfNull(transition);
        ReliableConnectedDeviceDelivery<string, string, string>.ValidateContract(contract);
        path = Path.GetFullPath(path);
        if (!LocalReliableRecipientOwnership.Owners.TryAdd(path, 0)) throw new InvalidOperationException("The store already has an owner in this process.");
        try
        {
            ct.ThrowIfCancellationRequested();
            Document doc;
            if (create)
            {
                ArgumentNullException.ThrowIfNull(initial);
                if (hubId == Guid.Empty || recipientDeviceId == Guid.Empty) throw new ArgumentException("Invalid store identity.");
                await using (var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                    marker.Flush(true);
                doc = new(1, contract, hubId, recipientDeviceId, SerializeState(initial, stateJson), []);
                byte[] bytes = Encode(doc);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".pending";
                bool created = false;
                try
                {
                    await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                    {
                        created = true;
                        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                        stream.Flush(true);
                    }
                    ct.ThrowIfCancellationRequested();
                    File.Move(temp, path, true);
                    created = false;
                }
                finally
                {
                    if (created)
                    {
                        try { File.Delete(temp); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
            else
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is <= 0 or > MaxFileBytes) throw new InvalidDataException("Invalid recipient store length.");
                byte[] bytes = new byte[checked((int)stream.Length)];
                await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                doc = JsonSerializer.Deserialize<Document>(bytes, StorageJson) ?? throw new InvalidDataException("Invalid recipient store.");
                ValidateDocument(doc, contract, stateJson);
            }
            return new(path, fence, contract, payloadJson, stateJson, transition, doc);
        }
        catch { LocalReliableRecipientOwnership.Owners.TryRemove(path, out _); throw; }
    }

    public Task ExecuteSendAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<TRoute> route, Func<CancellationToken, Task> send, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Sender fencing is a separate host responsibility.");

    public async Task<ReliableDeliveryReceipt?> ExecuteDestinationAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly,
        Func<CancellationToken, Task<ReliableDeliveryReceipt?>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ReliablePeerWire.ValidateLink(link); ReliablePeerWire.ValidateKeyForLink(key, link, queryOnly);
        if (key.Contract != contract) throw new InvalidDataException("Contract mismatch.");
        if (ambient.Value is not null) throw new InvalidOperationException("Nested destination transactions are not supported.");
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureActive();
            EnsureStoreIdentity(key);
            await using var lease = Track(await fence.AcquireAsync(link, key, queryOnly, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The host did not grant a destination lease."));
            cancellationToken.ThrowIfCancellationRequested();
            var context = new Context(key, queryOnly, cancellationToken);
            ambient.Value = context;
            try
            {
                var result = await operation(cancellationToken).ConfigureAwait(false);
                Task<ReliableDeliveryReceipt?>? work;
                lock (context.Sync) { context.Active = false; work = context.Work; }
                if (work is { IsCompleted: false }) { await work.ConfigureAwait(false); throw new InvalidOperationException("Destination callback did not await its work."); }
                if (context.Misused || work is null || !work.IsCompletedSuccessfully || work.Result != result || (!queryOnly && result is null))
                    throw new InvalidOperationException("Invalid destination callback result.");
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            finally
            {
                Task<ReliableDeliveryReceipt?>? work;
                lock (context.Sync) { context.Active = false; work = context.Work; }
                ambient.Value = null;
                if (work is { IsCompleted: false }) await work.ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    public async Task<ReliableDeliveryReceipt> ApplyAsync(ReliableDeliveryKey key, T value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        return await Start(key, false, value, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("Missing receipt.");
    }
    public Task<ReliableDeliveryReceipt?> QueryAsync(ReliableDeliveryKey key, CancellationToken cancellationToken) => Start(key, true, default, cancellationToken);

    private Task<ReliableDeliveryReceipt?> Start(ReliableDeliveryKey key, bool query, T? value, CancellationToken ct)
    {
        var context = ambient.Value ?? throw new InvalidOperationException("Recipient access requires its destination lease.");
        lock (context.Sync)
        {
            if (!context.Active || context.Claimed || context.Query != query || context.Key != key)
            {
                if (context.Active) context.Misused = true;
                throw new InvalidOperationException("Destination transaction is closed, already used, or mismatched.");
            }
            context.Claimed = true;
            return context.Work = RunAsync(context, value, ct);
        }
    }

    private async Task<ReliableDeliveryReceipt?> RunAsync(Context context, T? value, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.Token, ct);
        linked.Token.ThrowIfCancellationRequested();
        var key = context.Key;
        T? detached = default;
        if (!context.Query)
        {
            if (value is null || value.GetType() != typeof(T)) throw new InvalidDataException("Payload must have the exact registered DTO type.");
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, payloadJson);
            if (bytes.Length is 0 or > ReliableConnectedDeviceDelivery<string, string, string>.MaxPayloadBytes ||
                Convert.ToHexString(SHA256.HashData(bytes)) != key.Sha256) throw new InvalidDataException("Payload does not match its digest.");
            detached = JsonSerializer.Deserialize(bytes, payloadJson) ?? throw new InvalidDataException("Invalid payload.");
            if (detached.GetType() != typeof(T)) throw new InvalidDataException("Payload must have the exact registered DTO type.");
            if (!bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(detached, payloadJson)))
                throw new InvalidDataException("Payload does not round-trip exactly.");
        }
        var retained = document.Receipts.Find(k => k.HubId == key.HubId && k.RecipientDeviceId == key.RecipientDeviceId && k.DeliveryId == key.DeliveryId);
        if (retained is not null)
        {
            if (retained != key) throw new InvalidDataException("Delivery identity conflicts with retained evidence.");
            return new(retained);
        }
        if (context.Query) return null;
        if (document.Receipts.Count >= MaxReceipts) throw new InvalidOperationException("Recipient receipt capacity exhausted.");
        var oldState = JsonSerializer.Deserialize(document.State, stateJson) ?? throw new InvalidDataException("Invalid state.");
        var next = transition(oldState, detached!) ?? throw new InvalidDataException("Transition returned null.");
        var updated = new Document(1, contract, document.HubId, document.RecipientDeviceId, SerializeState(next, stateJson), [.. document.Receipts, key]);
        byte[] encoded = Encode(updated);
        linked.Token.ThrowIfCancellationRequested();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        bool tempCreated = false;
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                tempCreated = true;
                await stream.WriteAsync(encoded, linked.Token).ConfigureAwait(false);
                stream.Flush(true);
            }
            linked.Token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
            tempCreated = false;
            document = updated;
        }
        catch
        {
            fenced = true;
            if (tempCreated)
            {
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        return new(key);
    }

    /// <summary>Reads a detached state under the same authenticated host lease used for a receipt query.</summary>
    public async Task<TState> ReadStateAsync(ReliablePeerLink link, ReliableDeliveryKey key, CancellationToken cancellationToken = default)
    {
        ReliablePeerWire.ValidateLink(link); ReliablePeerWire.ValidateKeyForLink(key, link, true);
        if (key.Contract != contract) throw new InvalidDataException("Contract mismatch.");
        if (ambient.Value is not null) throw new InvalidOperationException("Nested destination transactions are not supported.");
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureActive();
            EnsureStoreIdentity(key);
            await using var lease = Track(await fence.AcquireAsync(link, key, true, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The host did not grant a destination lease."));
            cancellationToken.ThrowIfCancellationRequested();
            return JsonSerializer.Deserialize(document.State, stateJson) ?? throw new InvalidDataException("Invalid state.");
        }
        finally { gate.Release(); }
    }

    private static byte[] SerializeState(TState value, JsonTypeInfo<TState> json)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, json);
        var restored = JsonSerializer.Deserialize(bytes, json) ?? throw new InvalidDataException("Invalid state.");
        if (!bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(restored, json)))
            throw new InvalidDataException("State does not round-trip exactly.");
        return bytes;
    }
    private static byte[] Encode(Document doc)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, StorageJson);
        if (bytes.Length > MaxFileBytes) throw new InvalidOperationException("Recipient store capacity exhausted.");
        return bytes;
    }
    private static void ValidateDocument(Document doc, string contract, JsonTypeInfo<TState> stateJson)
    {
        if (doc.Version != 1 || doc.Contract != contract || doc.HubId == Guid.Empty || doc.RecipientDeviceId == Guid.Empty || doc.State is null || doc.Receipts is null || doc.Receipts.Count > MaxReceipts)
            throw new InvalidDataException("Invalid recipient store.");
        var restored = JsonSerializer.Deserialize(doc.State, stateJson) ?? throw new InvalidDataException("Invalid recipient store state.");
        if (!doc.State.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(restored, stateJson)))
            throw new InvalidDataException("Stored state does not round-trip exactly.");
        var ids = new HashSet<(Guid, Guid, Guid)>();
        foreach (var key in doc.Receipts)
        {
            ReliablePeerWire.ValidateKey(key);
            if (key.Contract != contract || key.HubId != doc.HubId || key.RecipientDeviceId != doc.RecipientDeviceId || !ids.Add((key.HubId, key.RecipientDeviceId, key.DeliveryId)))
                throw new InvalidDataException("Conflicting recipient evidence.");
        }
    }
    private void EnsureStoreIdentity(ReliableDeliveryKey key)
    {
        if (key.HubId != document.HubId || key.RecipientDeviceId != document.RecipientDeviceId)
            throw new InvalidDataException("Delivery does not match the store identity.");
    }
    private void EnsureActive()
    {
        if (disposed || fenced) throw new InvalidOperationException("The recipient owner is disposed or fenced.");
    }
    public async ValueTask DisposeAsync()
    {
        if (ambient.Value is not null) throw new InvalidOperationException("Cannot dispose from a destination callback.");
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (leaseReleaseUncertain) throw new InvalidOperationException("Lease release failed; retain the fenced owner.");
            if (!disposed) { disposed = true; LocalReliableRecipientOwnership.Owners.TryRemove(path, out _); }
        }
        finally { gate.Release(); }
    }
}
