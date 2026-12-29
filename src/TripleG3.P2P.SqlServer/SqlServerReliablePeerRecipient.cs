namespace TripleG3.P2P.SqlServer;

using System.Data;
using Microsoft.Data.SqlClient;
using TripleG3.P2P.Hubs;

/// <summary>Trusted service-side, same-database recipient transaction and destination fence.</summary>
/// <remarks>The host must supply an independently authenticated current link and trusted SQL-only participants.
/// Receiver and lookup results inside the destination callback are provisional until the outer destination call
/// returns after commit; never expose them from the callback. See USAGE.md for the trust boundary and rules.</remarks>
public sealed class SqlServerReliablePeerRecipient<T, TRoute> : IReliablePeerFence<TRoute>, IReliableConnectedDeviceReceiver<T>, IReliablePeerReceiptLookup
    where T : notnull where TRoute : notnull
{
    private readonly SqlServerHostAuthority authority;
    private readonly ConnectedDeviceHostLease lease;
    private readonly Func<SqlConnection, SqlTransaction, ReliablePeerLink, ReliableDeliveryKey, bool, CancellationToken, Task> ensureEligibility;
    private readonly Func<SqlConnection, SqlTransaction, ReliableDeliveryKey, T, CancellationToken, Task> apply;
    private readonly int commandTimeoutSeconds;
    private readonly AsyncLocal<Context?> ambient = new();

    private sealed class Context(SqlConnection connection, SqlTransaction transaction, ReliableDeliveryKey key, bool query, CancellationToken token)
    {
        public CancellationToken Token = token;
        public SqlConnection? Connection = connection;
        public SqlTransaction? Transaction = transaction;
        public readonly ReliableDeliveryKey Key = key;
        public readonly bool Query = query;
        public readonly object Sync = new();
        public bool Active;
        public bool Claimed;
        public bool Misused;
        public Task<ReliableDeliveryReceipt?>? Work;
    }

    public SqlServerReliablePeerRecipient(SqlServerHostAuthority authority, ConnectedDeviceHostLease lease,
        Func<SqlConnection, SqlTransaction, ReliablePeerLink, ReliableDeliveryKey, bool, CancellationToken, Task> ensureEligibility,
        Func<SqlConnection, SqlTransaction, ReliableDeliveryKey, T, CancellationToken, Task> apply,
        int commandTimeoutSeconds = 30)
    {
        this.authority = authority ?? throw new ArgumentNullException(nameof(authority));
        this.lease = lease ?? throw new ArgumentNullException(nameof(lease));
        this.ensureEligibility = ensureEligibility ?? throw new ArgumentNullException(nameof(ensureEligibility));
        this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
        if (commandTimeoutSeconds is < 1 or > 540) throw new ArgumentOutOfRangeException(nameof(commandTimeoutSeconds));
        this.commandTimeoutSeconds = commandTimeoutSeconds;
    }

    /// <summary>Sender-side fencing is a separate host responsibility.</summary>
    public Task ExecuteSendAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<TRoute> route, Func<CancellationToken, Task> send, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This recipient does not implement the sender fence.");

    public async Task<ReliableDeliveryReceipt?> ExecuteDestinationAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly,
        Func<CancellationToken, Task<ReliableDeliveryReceipt?>> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(operation);
        ValidateKey(key);
        if (link.HubId == Guid.Empty || link.Epoch <= 0 || link.HostDeviceId == Guid.Empty || link.RecipientDeviceId == Guid.Empty ||
            link.RouteConnectionId == Guid.Empty || link.HostDeviceId == link.RecipientDeviceId ||
            lease.Host.HubId != link.HubId || lease.Host.Epoch != link.Epoch || lease.Host.DeviceId != link.HostDeviceId ||
            key.HubId != link.HubId || key.RecipientDeviceId != link.RecipientDeviceId || key.OriginEpoch > link.Epoch ||
            (!queryOnly && (key.OriginEpoch != link.Epoch || key.SenderDeviceId != link.HostDeviceId)) ||
            (key.OriginEpoch == link.Epoch && key.SenderDeviceId != link.HostDeviceId))
            throw new InvalidDataException("Delivery does not match the current authenticated link and lease.");
        if (ambient.Value is not null) throw new InvalidOperationException("Nested recipient transactions are not supported.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.RevocationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(commandTimeoutSeconds));
        return await authority.ExecuteFencedAsync(lease, async (connection, transaction, ct) =>
        {
            var context = new Context(connection, transaction, key, queryOnly, ct);
            ambient.Value = context;
            try
            {
                await ensureEligibility(connection, transaction, link, key, queryOnly, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                lock (context.Sync) context.Active = true;
                var result = await operation(ct).ConfigureAwait(false);
                Task<ReliableDeliveryReceipt?>? work;
                lock (context.Sync)
                {
                    context.Active = false;
                    work = context.Work;
                    if (context.Misused) throw new InvalidOperationException("Recipient transaction was used more than once or mismatched.");
                }
                if (work is null) throw new InvalidOperationException("The destination callback did not invoke this recipient.");
                if (!work.IsCompleted)
                {
                    await work.ConfigureAwait(false);
                    throw new InvalidOperationException("The destination callback returned before recipient work completed.");
                }
                var actual = await work.ConfigureAwait(false);
                if (actual != result || (!queryOnly && actual is null))
                    throw new InvalidDataException("The destination callback returned an invalid recipient result.");
                ct.ThrowIfCancellationRequested();
                return actual;
            }
            finally
            {
                Task<ReliableDeliveryReceipt?>? work;
                lock (context.Sync) { context.Active = false; work = context.Work; }
                ambient.Value = null;
                try
                {
                    if (work is { IsCompleted: false }) await work.ConfigureAwait(false);
                }
                finally
                {
                    lock (context.Sync)
                    {
                        context.Connection = null;
                        context.Transaction = null;
                        context.Token = default;
                    }
                }
            }
        }, deadline.Token).ConfigureAwait(false);
    }

    public async Task<ReliableDeliveryReceipt> ApplyAsync(ReliableDeliveryKey key, T value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        var result = await Start(key, false, value, cancellationToken).ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Missing committed receipt.");
    }

    public Task<ReliableDeliveryReceipt?> QueryAsync(ReliableDeliveryKey key, CancellationToken cancellationToken) =>
        Start(key, true, default, cancellationToken);

    private Task<ReliableDeliveryReceipt?> Start(ReliableDeliveryKey key, bool query, T? value, CancellationToken ct)
    {
        var context = ambient.Value ?? throw new InvalidOperationException("Recipient access requires its destination transaction.");
        lock (context.Sync)
        {
            if (!context.Active || context.Claimed || context.Query != query || context.Key != key)
            {
                if (context.Active) context.Misused = true;
                throw new InvalidOperationException("Recipient transaction is closed, already used, or mismatched.");
            }
            context.Claimed = true;
            return context.Work = ExecuteAsync(context, value, ct);
        }
    }

    private async Task<ReliableDeliveryReceipt?> ExecuteAsync(Context context, T? value, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.Token, ct);
        ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        var key = context.Key;
        await using var command = Command(context, "SELECT OriginEpoch, SenderDeviceId, Contract, Sha256 FROM p2p.ReliableRecipientReceipt WITH (UPDLOCK, HOLDLOCK) WHERE HubId=@hub AND DeliveryId=@delivery AND RecipientDeviceId=@recipient");
        AddId(command, key);
        ReliableDeliveryKey? retained = null;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
                retained = new(key.HubId, reader.GetInt64(0), reader.GetGuid(1), key.RecipientDeviceId, key.DeliveryId, reader.GetString(2), reader.GetString(3));
        }
        if (retained is not null)
        {
            if (retained != key) throw new InvalidDataException("Delivery identity conflicts with retained receipt.");
            return new(retained);
        }
        if (context.Query) return null;
        await apply(context.Connection!, context.Transaction!, key, value!, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await using var insert = Command(context, "INSERT p2p.ReliableRecipientReceipt (HubId,DeliveryId,RecipientDeviceId,OriginEpoch,SenderDeviceId,Contract,Sha256) VALUES (@hub,@delivery,@recipient,@epoch,@sender,@contract,@digest)");
        AddId(insert, key);
        insert.Parameters.Add("@epoch", SqlDbType.BigInt).Value = key.OriginEpoch;
        insert.Parameters.Add("@sender", SqlDbType.UniqueIdentifier).Value = key.SenderDeviceId;
        insert.Parameters.Add("@contract", SqlDbType.NVarChar, 128).Value = key.Contract;
        insert.Parameters.Add("@digest", SqlDbType.Char, 64).Value = key.Sha256;
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return new(key);
    }

    private SqlCommand Command(Context context, string sql) => new(sql, context.Connection!, context.Transaction!) { CommandTimeout = commandTimeoutSeconds };
    private static void AddId(SqlCommand command, ReliableDeliveryKey key)
    {
        command.Parameters.Add("@hub", SqlDbType.UniqueIdentifier).Value = key.HubId;
        command.Parameters.Add("@delivery", SqlDbType.UniqueIdentifier).Value = key.DeliveryId;
        command.Parameters.Add("@recipient", SqlDbType.UniqueIdentifier).Value = key.RecipientDeviceId;
    }

    private static void ValidateKey(ReliableDeliveryKey key)
    {
        if (key is null || key.HubId == Guid.Empty || key.OriginEpoch <= 0 || key.SenderDeviceId == Guid.Empty ||
            key.RecipientDeviceId == Guid.Empty || key.SenderDeviceId == key.RecipientDeviceId || key.DeliveryId == Guid.Empty ||
            string.IsNullOrWhiteSpace(key.Contract) || key.Contract.Length > 128 || key.Sha256 is null || key.Sha256.Length != 64 ||
            key.Sha256.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("Invalid delivery key.");
        for (int i = 0; i < key.Contract.Length; i++)
        {
            if (char.IsHighSurrogate(key.Contract[i]))
            {
                if (++i >= key.Contract.Length || !char.IsLowSurrogate(key.Contract[i])) throw new InvalidDataException("Invalid contract encoding.");
            }
            else if (char.IsLowSurrogate(key.Contract[i])) throw new InvalidDataException("Invalid contract encoding.");
        }
    }
}
