using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TripleG3.P2P.Hubs;

/// <summary>Stable identity of one application delivery. The origin epoch never changes on reconnect.</summary>
public sealed record ReliableDeliveryKey(Guid HubId, long OriginEpoch, Guid SenderDeviceId, Guid RecipientDeviceId, Guid DeliveryId, string Contract, string Sha256);

/// <summary>UTF-8 JSON bytes and their complete identity. Treat payload bytes as untrusted input.</summary>
public sealed record ReliableDeliveryEnvelope(ReliableDeliveryKey Key, byte[] Payload);

/// <summary>Evidence that the recipient durably committed the exact delivery, not merely read or queued it.</summary>
public sealed record ReliableDeliveryReceipt(ReliableDeliveryKey Key);

/// <summary>Pending means a receipt query found no evidence; Uncertain means an attempted send may have committed.</summary>
public enum ReliableDeliveryAttempt { NotFound, Pending, Acknowledged, Stale, Uncertain }

public enum ReliableDeliveryLookupStatus { NotFound, Pending, Acknowledged }

/// <summary>NotFound has no evidence; Pending has an envelope; Acknowledged retains the exact committed receipt.</summary>
public sealed record ReliableDeliveryLookup(ReliableDeliveryLookupStatus Status, ReliableDeliveryEnvelope? Envelope, ReliableDeliveryReceipt? Receipt);

/// <summary>
/// Host-owned durable, linearizable ledger. Every method must atomically fence against the supplied
/// current authority lease at its commit/read point, including across hosts and process restarts.
/// Create atomically journals the entire bounded recipient batch, rejecting conflicting IDs and fencing
/// recipient eligibility at commit. Lookup distinguishes absence, a pending envelope, and a retained
/// acknowledged receipt with its complete key; it must never infer acknowledgement from missing data.
/// Retention must cover the host's entire reconciliation window, and deletion must not be represented as
/// acknowledgement. Lookup by delivery ID and recipient must identify exactly one retained key or fail;
/// it must never select arbitrarily among conflicting records. Acknowledge validates and atomically records
/// the exact pending key; duplicate exact acknowledgements are idempotent.
/// Exceptions and cancellation may mean an uncertain commit. Methods must honor cancellation and have
/// bounded external timeouts; the host must not use a cached or process-local epoch as authority.
/// </summary>
public interface IReliableConnectedDeviceLedger
{
    Task CreateAsync(ConnectedDeviceHostLease lease, IReadOnlyList<ReliableDeliveryEnvelope> envelopes, CancellationToken cancellationToken);
    Task<ReliableDeliveryLookup> LookupAsync(ConnectedDeviceHostLease lease, Guid deliveryId, Guid recipientDeviceId, CancellationToken cancellationToken);
    Task AcknowledgeAsync(ConnectedDeviceHostLease lease, ReliableDeliveryReceipt receipt, CancellationToken cancellationToken);
}

/// <summary>
/// Host-owned authenticated transport. Implementations must authenticate both endpoints, bind the
/// route and current host lease to the destination at the actual effect boundary, enforce membership
/// and revocation there, reject stale epochs, own/drain all callback work, and honor cancellation with
/// bounded I/O. A null receipt means no proven application commit. A local write is never a receipt.
/// Query must only return a recipient's retained durable receipt for the exact key, including the
/// original epoch, even when querying under a newer current host epoch. No callback may fabricate one.
/// </summary>
public interface IReliableConnectedDeviceTransport<TRoute> where TRoute : notnull
{
    Task<ReliableDeliveryReceipt?> SendAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<TRoute> route, ReliableDeliveryEnvelope envelope, CancellationToken cancellationToken);
    Task<ReliableDeliveryReceipt?> QueryReceiptAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<TRoute> route, ReliableDeliveryKey key, CancellationToken cancellationToken);
}

/// <summary>
/// Bounded, explicit per-recipient delivery over a connected-device hub and host-supplied durable
/// ledger and authenticated transport. The instance has one in-flight operation and no background work.
/// A ledger exception permanently fences this instance: recover using a newly acquired authoritative
/// lease and reconcile durable state, not by assuming that a failed commit rolled back. The host must
/// retain delivery IDs and roster externally if CreateAsync's result is uncertain. Delivery attempts and
/// receipt queries are explicit; this class does not schedule retries or claim exactly-once execution.
/// </summary>
public sealed class ReliableConnectedDeviceDelivery<TDevice, TRoute, TStream>
    where TDevice : notnull where TRoute : notnull where TStream : notnull
{
    public const int MaxRecipients = 64;
    public const int MaxPayloadBytes = 2048;
    private readonly IConnectedDeviceHub<TDevice, TRoute, TStream> hub;
    private readonly ConnectedDeviceHostLease lease;
    private readonly IReliableConnectedDeviceLedger ledger;
    private readonly IReliableConnectedDeviceTransport<TRoute> transport;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool fenced;

    public ReliableConnectedDeviceDelivery(IConnectedDeviceHub<TDevice, TRoute, TStream> hub, ConnectedDeviceHostLease lease,
        IReliableConnectedDeviceLedger ledger, IReliableConnectedDeviceTransport<TRoute> transport)
    {
        this.hub = hub ?? throw new ArgumentNullException(nameof(hub));
        this.lease = lease ?? throw new ArgumentNullException(nameof(lease));
        this.ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (lease.Host.HubId != hub.Snapshot.HubId || lease.Host.DeviceId == Guid.Empty || lease.Host.Epoch <= 0 || string.IsNullOrEmpty(lease.Credential))
            throw new ArgumentException("Invalid host lease.", nameof(lease));
    }

    /// <summary>Atomically journals the hub's current broadcast roster. The sender must be the leased host.</summary>
    public Task<IReadOnlyList<ReliableDeliveryKey>> CreateBroadcastAsync<T>(DeviceConnection sender, Guid deliveryId,
        string contract, T value, JsonTypeInfo<T> json, CancellationToken cancellationToken = default) where T : notnull =>
        CreateAsync(sender, deliveryId, null, contract, value, json, cancellationToken);

    /// <summary>Atomically journals one currently connected recipient.</summary>
    public async Task<ReliableDeliveryKey> CreateToAsync<T>(DeviceConnection sender, Guid recipientDeviceId, Guid deliveryId,
        string contract, T value, JsonTypeInfo<T> json, CancellationToken cancellationToken = default) where T : notnull
    {
        if (recipientDeviceId == Guid.Empty || recipientDeviceId == sender.DeviceId) throw new ArgumentException("Invalid recipient.", nameof(recipientDeviceId));
        return (await CreateAsync(sender, deliveryId, recipientDeviceId, contract, value, json, cancellationToken).ConfigureAwait(false)).Single();
    }

    private async Task<IReadOnlyList<ReliableDeliveryKey>> CreateAsync<T>(DeviceConnection sender, Guid deliveryId, Guid? recipientDeviceId,
        string contract, T value, JsonTypeInfo<T> json, CancellationToken cancellationToken) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(json);
        ValidateContract(contract);
        if (deliveryId == Guid.Empty || sender.DeviceId != lease.Host.DeviceId) throw new ArgumentException("Invalid delivery or sender.");
        Enter(cancellationToken);
        try
        {
            using var linked = Link(cancellationToken);
            using var stream = new LimitedStream();
            JsonSerializer.Serialize(stream, value, json);
            byte[] payload = stream.ToArray();
            string digest = Convert.ToHexString(SHA256.HashData(payload));
            var dispatch = recipientDeviceId is { } recipient
                ? hub.RouteTo(sender, recipient, deliveryId)
                : hub.Broadcast(sender, deliveryId);
            if (dispatch.Recipients.Count > MaxRecipients) throw new InvalidOperationException("Recipient limit exceeded.");
            var envelopes = dispatch.Recipients.Select(route => new ReliableDeliveryEnvelope(
                new(lease.Host.HubId, lease.Host.Epoch, sender.DeviceId, route.DeviceId, deliveryId, contract, digest), payload.ToArray())).ToArray();
            if (envelopes.Length == 0) return Array.Empty<ReliableDeliveryKey>();
            await StoreAsync(() => ledger.CreateAsync(lease, envelopes, linked.Token)).ConfigureAwait(false);
            return Array.AsReadOnly(envelopes.Select(e => e.Key).ToArray());
        }
        finally { gate.Release(); }
    }

    /// <summary>Explicitly sends a pending delivery or queries its retained receipt without resending.</summary>
    /// <remarks>The caller supplies the complete retained key, including the original epoch and digest.
    /// Query-only never sends; no receipt on a query leaves the ledger pending without proving non-delivery.
    /// Missing ledger evidence is NotFound, not proof of non-delivery or acknowledgement. Sending is an
    /// explicit caller decision, including after an uncertain result; safe retry requires the host's atomic
    /// recipient deduplication and current authorization. Routes and tokens are advisory checks: the host's
    /// transport and ledger must enforce revocation and authorization atomically at their effect boundaries.</remarks>
    public async Task<ReliableDeliveryAttempt> AttemptAsync(DeviceConnection sender, ReliableDeliveryKey expectedKey,
        bool queryOnly, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedKey);
        ValidateKey(expectedKey);
        if (sender.DeviceId != lease.Host.DeviceId || expectedKey.HubId != lease.Host.HubId ||
            expectedKey.OriginEpoch > lease.Host.Epoch ||
            (expectedKey.OriginEpoch == lease.Host.Epoch && expectedKey.SenderDeviceId != sender.DeviceId))
            throw new ArgumentException("Invalid delivery identity.");
        Guid deliveryId = expectedKey.DeliveryId;
        Guid recipientDeviceId = expectedKey.RecipientDeviceId;
        Enter(cancellationToken);
        try
        {
            using var linked = Link(cancellationToken);
            var lookup = await StoreAsync(() => ledger.LookupAsync(lease, deliveryId, recipientDeviceId, linked.Token)).ConfigureAwait(false);
            if (linked.IsCancellationRequested) throw new OperationCanceledException(linked.Token);
            if (lookup is null) throw new InvalidDataException("Ledger returned no lookup result.");
            if (lookup.Status == ReliableDeliveryLookupStatus.NotFound && lookup.Envelope is null && lookup.Receipt is null)
                return ReliableDeliveryAttempt.NotFound;
            if (lookup.Status == ReliableDeliveryLookupStatus.Acknowledged && lookup.Envelope is null && lookup.Receipt is not null)
            {
                if (lookup.Receipt.Key != expectedKey) throw new InvalidDataException("Ledger returned a mismatched acknowledgement.");
                return ReliableDeliveryAttempt.Acknowledged;
            }
            if (lookup.Status != ReliableDeliveryLookupStatus.Pending || lookup.Envelope is null || lookup.Receipt is not null)
                throw new InvalidDataException("Invalid ledger lookup result.");
            var envelope = lookup.Envelope;
            ValidateEnvelope(envelope);
            envelope = new ReliableDeliveryEnvelope(envelope.Key, envelope.Payload.ToArray());
            ValidateEnvelope(envelope);
            if (envelope.Key != expectedKey) throw new InvalidDataException("Ledger returned a mismatched delivery.");
            if (!queryOnly && envelope.Key.OriginEpoch != lease.Host.Epoch) return ReliableDeliveryAttempt.Stale;
            ConnectedDeviceRoute<TRoute> route;
            try { route = hub.RouteTo(sender, recipientDeviceId, deliveryId).Recipients.Single(); }
            catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or ObjectDisposedException) { return ReliableDeliveryAttempt.Stale; }
            if (!IsRouteCurrent(route)) return ReliableDeliveryAttempt.Stale;
            using var routeLinked = CancellationTokenSource.CreateLinkedTokenSource(linked.Token, route.RevocationToken);
            if (routeLinked.IsCancellationRequested) return ReliableDeliveryAttempt.Stale;
            ReliableDeliveryReceipt? receipt;
            try
            {
                receipt = queryOnly
                    ? await transport.QueryReceiptAsync(lease, route, envelope.Key, routeLinked.Token).ConfigureAwait(false)
                    : await transport.SendAsync(lease, route, envelope, routeLinked.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException) { return ReliableDeliveryAttempt.Uncertain; }
            if (routeLinked.IsCancellationRequested || !IsRouteCurrent(route)) return ReliableDeliveryAttempt.Uncertain;
            if (receipt is null) return queryOnly ? ReliableDeliveryAttempt.Pending : ReliableDeliveryAttempt.Uncertain;
            if (receipt.Key != envelope.Key) throw new InvalidDataException("Receipt identity mismatch.");
            await StoreAsync(() => ledger.AcknowledgeAsync(lease, receipt, routeLinked.Token)).ConfigureAwait(false);
            return routeLinked.IsCancellationRequested || !IsRouteCurrent(route)
                ? ReliableDeliveryAttempt.Uncertain : ReliableDeliveryAttempt.Acknowledged;
        }
        finally { gate.Release(); }
    }

    private bool IsRouteCurrent(ConnectedDeviceRoute<TRoute> route)
    {
        try { return hub.IsRouteCurrent(route); }
        catch (ObjectDisposedException) { return false; }
    }

    private void Enter(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!gate.Wait(0)) throw new InvalidOperationException("Another delivery operation is in progress.");
        if (fenced || lease.RevocationToken.IsCancellationRequested)
        {
            gate.Release();
            throw new InvalidOperationException("The delivery owner is fenced.");
        }
    }

    private CancellationTokenSource Link(CancellationToken token) => CancellationTokenSource.CreateLinkedTokenSource(token, lease.RevocationToken);
    private async Task StoreAsync(Func<Task> action)
    {
        try { await action().ConfigureAwait(false); }
        catch { fenced = true; throw; }
    }
    private async Task<T> StoreAsync<T>(Func<Task<T>> action)
    {
        try { return await action().ConfigureAwait(false); }
        catch { fenced = true; throw; }
    }

    internal static void ValidateContract(string contract)
    {
        if (string.IsNullOrWhiteSpace(contract) || contract.Length > 128) throw new ArgumentException("Invalid contract identifier.", nameof(contract));
    }

    private static void ValidateKey(ReliableDeliveryKey key)
    {
        if (key.HubId == Guid.Empty || key.SenderDeviceId == Guid.Empty || key.RecipientDeviceId == Guid.Empty ||
            key.DeliveryId == Guid.Empty || key.OriginEpoch <= 0 || key.Sha256 is null || key.Sha256.Length != 64 ||
            key.Sha256.Any(c => !((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'))))
            throw new InvalidDataException("Invalid delivery key.");
        ValidateContract(key.Contract);
    }

    internal static void ValidateEnvelope(ReliableDeliveryEnvelope envelope)
    {
        if (envelope.Key is null || envelope.Payload is null || envelope.Payload.Length is 0 or > MaxPayloadBytes)
            throw new InvalidDataException("Invalid delivery envelope.");
        ValidateKey(envelope.Key);
        if (envelope.Key.Sha256 != Convert.ToHexString(SHA256.HashData(envelope.Payload)))
            throw new InvalidDataException("Invalid delivery digest.");
    }

    private sealed class LimitedStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > MaxPayloadBytes - Length) throw new InvalidDataException("Payload limit exceeded.");
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > MaxPayloadBytes - Length) throw new InvalidDataException("Payload limit exceeded.");
            base.Write(buffer);
        }
    }
}

/// <summary>
/// Recipient's authenticated, lease-fenced durable application transaction. Apply must atomically
/// deduplicate by the entire key, commit the application effect and retain its receipt together; a
/// conflicting reuse of an ID must fail. It must return a receipt only after that commit is durable.
/// A failed or cancelled call has an uncertain result and must be reconciled, not blindly reapplied.
/// The implementation owns and drains its callbacks and must bound I/O and respect cancellation.
/// </summary>
public interface IReliableConnectedDeviceReceiver<T> where T : notnull
{
    Task<ReliableDeliveryReceipt> ApplyAsync(ReliableDeliveryKey key, T value, CancellationToken cancellationToken);
}

/// <summary>Validates a typed delivery before invoking the host's atomic recipient transaction.</summary>
public static class ReliableConnectedDeviceRecipient
{
    /// <summary>
    /// The caller must derive the identities and current epoch from authenticated, authoritative link
    /// state, not the envelope. The receiver must fence authorization and epoch atomically at commit;
    /// a pre-check and cancellation alone cannot guarantee revocation or cross-host exclusivity.
    /// </summary>
    public static async Task<ReliableDeliveryReceipt> ApplyAsync<T>(ReliableDeliveryEnvelope envelope, Guid hubId,
        long currentEpoch, Guid authenticatedSender, Guid localRecipient, string contract, JsonTypeInfo<T> json,
        IReliableConnectedDeviceReceiver<T> receiver, CancellationToken cancellationToken = default) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(receiver);
        ReliableConnectedDeviceDelivery<string, string, string>.ValidateEnvelope(envelope);
        var snapshot = new ReliableDeliveryEnvelope(envelope.Key, envelope.Payload.ToArray());
        ReliableConnectedDeviceDelivery<string, string, string>.ValidateEnvelope(snapshot);
        if (snapshot.Key.HubId != hubId || snapshot.Key.OriginEpoch != currentEpoch || snapshot.Key.SenderDeviceId != authenticatedSender ||
            snapshot.Key.RecipientDeviceId != localRecipient || snapshot.Key.Contract != contract)
            throw new InvalidDataException("Unauthenticated, stale or mismatched delivery.");
        T value = JsonSerializer.Deserialize(snapshot.Payload, json) ?? throw new InvalidDataException("Null typed payload.");
        var receipt = await receiver.ApplyAsync(snapshot.Key, value, cancellationToken).ConfigureAwait(false);
        if (receipt is null || receipt.Key != snapshot.Key) throw new InvalidDataException("Receiver returned a mismatched receipt.");
        return receipt;
    }
}
