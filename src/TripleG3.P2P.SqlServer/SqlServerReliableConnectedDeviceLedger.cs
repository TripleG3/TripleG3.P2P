namespace TripleG3.P2P.SqlServer;

using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using TripleG3.P2P.Hubs;

/// <summary>A SQL-backed delivery ledger for use only by an authenticated, trusted service.</summary>
/// <remarks>
/// Apply DeliverySchema.sql after the shipped LeaseSchema.sql. Retain all rows for the entire
/// reconciliation window; deleting a row never constitutes a receipt. SQL access must be restricted
/// to the service; this class does not authenticate callers or supply credentials to clients.
/// The required eligibility participant must validate the sender and every recipient against the
/// authoritative SQL policy on the supplied connection and transaction, taking predicate/range locks
/// (including absent rows and revocation) held until commit. Every policy writer must obey that same
/// protocol. It must not commit, rollback, dispose, mutate lease state, use another connection, perform
/// external effects, or leave work running. It must respect cancellation and bound its own commands.
/// This integration cannot establish completeness of a broadcast roster or fence external authorities,
/// subsequent transport, or recipient application. Exceptions and cancellation have uncertain outcomes;
/// reconcile retained keys under a newly acquired lease rather than assuming rollback.
/// </remarks>
public sealed class SqlServerReliableConnectedDeviceLedger : IReliableConnectedDeviceLedger
{
    private const int MaxRecipients = 64;
    private const int MaxPayloadBytes = 2048;
    private readonly SqlServerHostAuthority authority;
    private readonly Func<SqlConnection, SqlTransaction, ConnectedDeviceHostLease, IReadOnlyList<ReliableDeliveryKey>, CancellationToken, Task> ensureEligibility;
    private readonly int commandTimeoutSeconds;

    public SqlServerReliableConnectedDeviceLedger(SqlServerHostAuthority authority,
        Func<SqlConnection, SqlTransaction, ConnectedDeviceHostLease, IReadOnlyList<ReliableDeliveryKey>, CancellationToken, Task> ensureEligibility,
        int commandTimeoutSeconds = 30)
    {
        this.authority = authority ?? throw new ArgumentNullException(nameof(authority));
        this.ensureEligibility = ensureEligibility ?? throw new ArgumentNullException(nameof(ensureEligibility));
        if (commandTimeoutSeconds is < 1 or > 540) throw new ArgumentOutOfRangeException(nameof(commandTimeoutSeconds));
        this.commandTimeoutSeconds = commandTimeoutSeconds;
    }

    public async Task CreateAsync(ConnectedDeviceHostLease lease, IReadOnlyList<ReliableDeliveryEnvelope> envelopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(envelopes);
        if (envelopes.Count is < 1 or > MaxRecipients) throw new ArgumentException("Invalid batch size.", nameof(envelopes));
        var batch = new ReliableDeliveryEnvelope[envelopes.Count];
        var ids = new HashSet<(Guid, Guid)>();
        for (int i = 0; i < batch.Length; i++)
        {
            var envelope = envelopes[i] ?? throw new ArgumentException("Null envelope.", nameof(envelopes));
            ArgumentNullException.ThrowIfNull(envelope.Payload);
            var snapshot = new ReliableDeliveryEnvelope(envelope.Key, envelope.Payload.ToArray());
            ValidateEnvelope(snapshot);
            if (snapshot.Key.HubId != lease.Host.HubId || snapshot.Key.OriginEpoch != lease.Host.Epoch ||
                snapshot.Key.SenderDeviceId != lease.Host.DeviceId || snapshot.Key.RecipientDeviceId == lease.Host.DeviceId ||
                !ids.Add((snapshot.Key.DeliveryId, snapshot.Key.RecipientDeviceId)))
                throw new ArgumentException("Invalid or duplicate batch identity.", nameof(envelopes));
            batch[i] = snapshot;
        }
        var keys = Array.AsReadOnly(batch.Select(e => e.Key).ToArray());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.RevocationToken);
        await authority.ExecuteFencedAsync(lease, async (connection, transaction, ct) =>
        {
            await ensureEligibility(connection, transaction, lease, keys, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            foreach (var envelope in batch)
            {
                var existing = await ReadAsync(connection, transaction, envelope.Key.HubId, envelope.Key.DeliveryId, envelope.Key.RecipientDeviceId, ct).ConfigureAwait(false);
                if (existing is not null)
                {
                    if (existing.Value.Key != envelope.Key || !existing.Value.Payload.AsSpan().SequenceEqual(envelope.Payload))
                        throw new InvalidDataException("Delivery identity conflicts with retained evidence.");
                    continue;
                }
                await using var command = Command(connection, transaction, "INSERT p2p.ReliableDelivery (HubId, DeliveryId, RecipientDeviceId, OriginEpoch, SenderDeviceId, Contract, Sha256, Payload, Acknowledged) VALUES (@hub,@delivery,@recipient,@epoch,@sender,@contract,@digest,@payload,0)");
                AddId(command, envelope.Key.HubId, envelope.Key.DeliveryId, envelope.Key.RecipientDeviceId);
                command.Parameters.Add("@epoch", SqlDbType.BigInt).Value = envelope.Key.OriginEpoch;
                command.Parameters.Add("@sender", SqlDbType.UniqueIdentifier).Value = envelope.Key.SenderDeviceId;
                command.Parameters.Add("@contract", SqlDbType.NVarChar, 128).Value = envelope.Key.Contract;
                command.Parameters.Add("@digest", SqlDbType.Char, 64).Value = envelope.Key.Sha256;
                command.Parameters.Add("@payload", SqlDbType.VarBinary, 2048).Value = envelope.Payload;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            return true;
        }, linked.Token).ConfigureAwait(false);
    }

    public async Task<ReliableDeliveryLookup> LookupAsync(ConnectedDeviceHostLease lease, Guid deliveryId, Guid recipientDeviceId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (deliveryId == Guid.Empty || recipientDeviceId == Guid.Empty) throw new ArgumentException("Invalid delivery identity.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.RevocationToken);
        return await authority.ExecuteFencedAsync(lease, async (connection, transaction, ct) =>
        {
            var row = await ReadAsync(connection, transaction, lease.Host.HubId, deliveryId, recipientDeviceId, ct).ConfigureAwait(false);
            if (row is null) return new ReliableDeliveryLookup(ReliableDeliveryLookupStatus.NotFound, null, null);
            return row.Value.Acknowledged
                ? new ReliableDeliveryLookup(ReliableDeliveryLookupStatus.Acknowledged, null, new(row.Value.Key))
                : new ReliableDeliveryLookup(ReliableDeliveryLookupStatus.Pending, new(row.Value.Key, row.Value.Payload), null);
        }, linked.Token).ConfigureAwait(false);
    }

    public async Task AcknowledgeAsync(ConnectedDeviceHostLease lease, ReliableDeliveryReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(receipt);
        ValidateKey(receipt.Key);
        if (receipt.Key.HubId != lease.Host.HubId || receipt.Key.OriginEpoch > lease.Host.Epoch)
            throw new ArgumentException("Invalid receipt identity.", nameof(receipt));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.RevocationToken);
        await authority.ExecuteFencedAsync(lease, async (connection, transaction, ct) =>
        {
            var row = await ReadAsync(connection, transaction, receipt.Key.HubId, receipt.Key.DeliveryId, receipt.Key.RecipientDeviceId, ct).ConfigureAwait(false);
            if (row is null || row.Value.Key != receipt.Key) throw new InvalidDataException("Receipt does not match retained delivery.");
            if (!row.Value.Acknowledged)
            {
                await using var command = Command(connection, transaction, "UPDATE p2p.ReliableDelivery SET Acknowledged=1 WHERE HubId=@hub AND DeliveryId=@delivery AND RecipientDeviceId=@recipient");
                AddId(command, receipt.Key.HubId, receipt.Key.DeliveryId, receipt.Key.RecipientDeviceId);
                if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) throw new InvalidDataException("Delivery disappeared.");
            }
            return true;
        }, linked.Token).ConfigureAwait(false);
    }

    private async Task<(ReliableDeliveryKey Key, byte[] Payload, bool Acknowledged)?> ReadAsync(SqlConnection connection, SqlTransaction transaction, Guid hub, Guid delivery, Guid recipient, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, "SELECT OriginEpoch, SenderDeviceId, Contract, Sha256, Payload, Acknowledged FROM p2p.ReliableDelivery WITH (UPDLOCK, HOLDLOCK) WHERE HubId=@hub AND DeliveryId=@delivery AND RecipientDeviceId=@recipient");
        AddId(command, hub, delivery, recipient);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        var key = new ReliableDeliveryKey(hub, reader.GetInt64(0), reader.GetGuid(1), recipient, delivery, reader.GetString(2), reader.GetString(3));
        var envelope = new ReliableDeliveryEnvelope(key, (byte[])reader.GetValue(4));
        ValidateEnvelope(envelope);
        return (key, envelope.Payload, reader.GetBoolean(5));
    }

    private SqlCommand Command(SqlConnection connection, SqlTransaction transaction, string sql) =>
        new(sql, connection, transaction) { CommandTimeout = commandTimeoutSeconds };

    private static void AddId(SqlCommand command, Guid hub, Guid delivery, Guid recipient)
    {
        command.Parameters.Add("@hub", SqlDbType.UniqueIdentifier).Value = hub;
        command.Parameters.Add("@delivery", SqlDbType.UniqueIdentifier).Value = delivery;
        command.Parameters.Add("@recipient", SqlDbType.UniqueIdentifier).Value = recipient;
    }

    private static void ValidateEnvelope(ReliableDeliveryEnvelope envelope)
    {
        ValidateKey(envelope.Key);
        if (envelope.Payload.Length is 0 or > MaxPayloadBytes ||
            envelope.Key.Sha256 != Convert.ToHexString(SHA256.HashData(envelope.Payload)))
            throw new InvalidDataException("Invalid delivery payload or digest.");
    }

    private static void ValidateKey(ReliableDeliveryKey key)
    {
        if (key is null || key.HubId == Guid.Empty || key.DeliveryId == Guid.Empty || key.SenderDeviceId == Guid.Empty ||
            key.RecipientDeviceId == Guid.Empty || key.OriginEpoch <= 0 || string.IsNullOrWhiteSpace(key.Contract) ||
            key.Contract.Length > 128 || !IsValidUtf16(key.Contract) || key.Sha256 is null || key.Sha256.Length != 64 ||
            key.Sha256.Any(c => !((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'))))
            throw new InvalidDataException("Invalid delivery key.");
    }

    private static bool IsValidUtf16(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (++i >= value.Length || !char.IsLowSurrogate(value[i])) return false;
            }
            else if (char.IsLowSurrogate(value[i])) return false;
        }
        return true;
    }
}
