using System.Security.Cryptography;
using System.Text;
using System.Transactions;
using Microsoft.Data.SqlClient;
using TripleG3.P2P.Hubs;
using TripleG3.P2P.SqlServer;
using Xunit;

public sealed class SqlServerReliableConnectedDeviceLedgerTests : IAsyncLifetime
{
    private readonly string database = "P2P_Delivery_Test_" + Guid.NewGuid().ToString("N");
    private const string Master = "Server=(localdb)\\MSSQLLocalDB;Database=master;Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private string ConnectionString => $"Server=(localdb)\\MSSQLLocalDB;Database={database};Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private bool created;
    private readonly Guid hub = Guid.NewGuid();
    private SqlServerHostAuthority Authority() => new(ConnectionString, TimeSpan.FromSeconds(120), 10);
    private SqlServerReliableConnectedDeviceLedger Ledger(SqlServerHostAuthority authority) => new(authority, Eligibility, 10);

    public async Task InitializeAsync()
    {
        await using var master = new SqlConnection(Master);
        await master.OpenAsync();
        await using (var command = new SqlCommand($"CREATE DATABASE [{database}]", master) { CommandTimeout = 30 })
            await command.ExecuteNonQueryAsync();
        created = true;
        await Apply("LeaseSchema.sql");
        await Execute("CREATE TABLE dbo.Eligible (Recipient uniqueidentifier NOT NULL PRIMARY KEY, Allowed bit NOT NULL)");
    }

    public async Task DisposeAsync()
    {
        if (!created) return;
        await using var master = new SqlConnection(Master);
        await master.OpenAsync();
        await using var command = new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]", master) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task UpgradePreservesLeaseAndRecreationRetainsThirtyRecipientsAndExactReceipts()
    {
        var authority = Authority();
        var lease = (await authority.TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        await Apply("DeliverySchema.sql");
        Assert.Equal(lease.Host, await Authority().ReadAsync(hub, default));
        var batch = MakeBatch(lease, 32);
        await Allow(batch);
        await Ledger(authority).CreateAsync(lease, batch, default);
        var reopened = Ledger(Authority());
        await reopened.CreateAsync(lease, batch, default);
        foreach (var envelope in batch)
        {
            var found = await reopened.LookupAsync(lease, envelope.Key.DeliveryId, envelope.Key.RecipientDeviceId, default);
            Assert.Equal(ReliableDeliveryLookupStatus.Pending, found.Status);
            Assert.Equal(envelope.Key, found.Envelope!.Key);
            Assert.Equal(envelope.Payload, found.Envelope.Payload);
        }
        var key = batch[0].Key;
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.AcknowledgeAsync(lease, new(key with { Contract = "wrong" }), default));
        await reopened.AcknowledgeAsync(lease, new(key), default);
        await reopened.AcknowledgeAsync(lease, new(key), default);
        var ack = await Ledger(Authority()).LookupAsync(lease, key.DeliveryId, key.RecipientDeviceId, default);
        Assert.Equal(ReliableDeliveryLookupStatus.Acknowledged, ack.Status);
        Assert.Null(ack.Envelope);
        Assert.Equal(key, ack.Receipt!.Key);
        Assert.Equal(ReliableDeliveryLookupStatus.NotFound, (await reopened.LookupAsync(lease, Guid.NewGuid(), key.RecipientDeviceId, default)).Status);
        Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await reopened.LookupAsync(lease, batch[1].Key.DeliveryId, batch[1].Key.RecipientDeviceId, default)).Status);
    }

    [Fact]
    public async Task FreshSchemaConcurrentConflictsRollbackAndStaleLeaseIsRejected()
    {
        await Apply("DeliverySchema.sql");
        var authority = Authority();
        var lease = (await authority.TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var first = MakeBatch(lease, 1);
        var other = first[0] with { Key = first[0].Key with { Contract = "other" } };
        await Allow(first);
        async Task<bool> TryCreate(ReliableDeliveryEnvelope e)
        {
            try { await Ledger(Authority()).CreateAsync(lease, [e], default); return true; }
            catch (InvalidDataException) { return false; }
        }
        var results = await Task.WhenAll(TryCreate(first[0]), TryCreate(other));
        Assert.Single(results, value => value);
        var retained = await Ledger(authority).LookupAsync(lease, first[0].Key.DeliveryId, first[0].Key.RecipientDeviceId, default);
        var extra = MakeBatch(lease, 1)[0];
        await Allow([extra]);
        var conflicting = retained.Envelope! with { Key = retained.Envelope.Key with { Contract = "conflict" } };
        await Assert.ThrowsAsync<InvalidDataException>(() => Ledger(authority).CreateAsync(lease, [extra, conflicting], default));
        Assert.Equal(ReliableDeliveryLookupStatus.NotFound, (await Ledger(authority).LookupAsync(lease, extra.Key.DeliveryId, extra.Key.RecipientDeviceId, default)).Status);
        await authority.ReleaseAsync(lease, default);
        var replacement = (await Authority().TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Ledger(authority).LookupAsync(lease, first[0].Key.DeliveryId, first[0].Key.RecipientDeviceId, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Ledger(authority).AcknowledgeAsync(lease, new(retained.Envelope!.Key), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Ledger(authority).CreateAsync(lease, first, default));
        await Ledger(Authority()).AcknowledgeAsync(replacement, new(retained.Envelope!.Key), default);
        Assert.Equal(ReliableDeliveryLookupStatus.Acknowledged, (await Ledger(Authority()).LookupAsync(replacement, first[0].Key.DeliveryId, first[0].Key.RecipientDeviceId, default)).Status);
    }

    [Fact]
    public async Task EligibilityDenialAndDatabaseFailureRollbackWithoutInferringReceipts()
    {
        await Apply("DeliverySchema.sql");
        var authority = Authority(); var lease = (await authority.TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var batch = MakeBatch(lease, 2);
        await Allow([batch[0]]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Ledger(authority).CreateAsync(lease, batch, default));
        Assert.Equal(ReliableDeliveryLookupStatus.NotFound, (await Ledger(authority).LookupAsync(lease, batch[0].Key.DeliveryId, batch[0].Key.RecipientDeviceId, default)).Status);
        await Allow([batch[1]]);
        await Execute("CREATE TRIGGER p2p.FailDelivery ON p2p.ReliableDelivery AFTER INSERT AS THROW 51000, 'synthetic failure', 1;");
        await Assert.ThrowsAsync<SqlException>(() => Ledger(authority).CreateAsync(lease, batch, default));
        await Execute("DROP TRIGGER p2p.FailDelivery");
        Assert.Equal(ReliableDeliveryLookupStatus.NotFound, (await Ledger(authority).LookupAsync(lease, batch[0].Key.DeliveryId, batch[0].Key.RecipientDeviceId, default)).Status);
        // Simulate lost responses after known commits; reconciliation must use retained evidence.
        async Task LostCreateReply() { await Ledger(authority).CreateAsync(lease, batch, default); throw new IOException("lost response"); }
        await Assert.ThrowsAsync<IOException>(LostCreateReply);
        Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await Ledger(Authority()).LookupAsync(lease, batch[0].Key.DeliveryId, batch[0].Key.RecipientDeviceId, default)).Status);
        async Task LostReply() { await Ledger(authority).AcknowledgeAsync(lease, new(batch[0].Key), default); throw new IOException("lost response"); }
        await Assert.ThrowsAsync<IOException>(LostReply);
        Assert.Equal(ReliableDeliveryLookupStatus.Acknowledged, (await Ledger(Authority()).LookupAsync(lease, batch[0].Key.DeliveryId, batch[0].Key.RecipientDeviceId, default)).Status);
        Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await Ledger(Authority()).LookupAsync(lease, batch[1].Key.DeliveryId, batch[1].Key.RecipientDeviceId, default)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AmbientRollbackCannotUndoSuccessfulAuthorityAndLedgerOperations(bool explicitEnlist)
    {
        await Apply("DeliverySchema.sql");
        var builder = new SqlConnectionStringBuilder(ConnectionString) { Enlist = explicitEnlist };
        var authority = new SqlServerHostAuthority(builder.ConnectionString, TimeSpan.FromSeconds(120), 10);
        ConnectedDeviceHostLease lease;
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            lease = (await authority.TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        }
        Assert.Equal(lease.Host, await Authority().ReadAsync(hub, default));
        var batch = MakeBatch(lease, 1); await Allow(batch);
        bool checkedConnection = false;
        var ledger = new SqlServerReliableConnectedDeviceLedger(authority, async (connection, transaction, l, keys, ct) =>
        {
            Assert.False(new SqlConnectionStringBuilder(connection.ConnectionString).Enlist);
            Assert.Same(connection, transaction.Connection);
            checkedConnection = true;
            await Eligibility(connection, transaction, l, keys, ct);
        }, 10);
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await ledger.CreateAsync(lease, batch, default);
        }
        Assert.True(checkedConnection);
        Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await Ledger(Authority()).LookupAsync(lease, batch[0].Key.DeliveryId, batch[0].Key.RecipientDeviceId, default)).Status);
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await ledger.AcknowledgeAsync(lease, new(batch[0].Key), default);
        }
        Assert.Equal(batch[0].Key, (await Ledger(Authority()).LookupAsync(lease, batch[0].Key.DeliveryId, batch[0].Key.RecipientDeviceId, default)).Receipt!.Key);
    }

    [Fact]
    public async Task ContractsRejectUnpairedSurrogatesAndRoundTripValidPairExactly()
    {
        await Apply("DeliverySchema.sql");
        var authority = Authority(); var lease = (await authority.TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var batch = MakeBatch(lease, 1); await Allow(batch);
        var ledger = Ledger(authority);
        foreach (var contract in new[] { "bad\uD800", "bad\uDC00", "\uD800x", "\uDC00\uD800" })
        {
            var invalid = batch[0] with { Key = batch[0].Key with { Contract = contract } };
            await Assert.ThrowsAsync<InvalidDataException>(() => ledger.CreateAsync(lease, [invalid], default));
            Assert.Equal(ReliableDeliveryLookupStatus.NotFound, (await ledger.LookupAsync(lease, invalid.Key.DeliveryId, invalid.Key.RecipientDeviceId, default)).Status);
        }
        var valid = batch[0] with { Key = batch[0].Key with { Contract = "message.\uD83D\uDE80.v1" } };
        await ledger.CreateAsync(lease, [valid], default);
        Assert.Equal(valid.Key, (await ledger.LookupAsync(lease, valid.Key.DeliveryId, valid.Key.RecipientDeviceId, default)).Envelope!.Key);
        await ledger.AcknowledgeAsync(lease, new(valid.Key), default);
        Assert.Equal(valid.Key, (await ledger.LookupAsync(lease, valid.Key.DeliveryId, valid.Key.RecipientDeviceId, default)).Receipt!.Key);
    }

    [Fact]
    public async Task CancellationAndLeaseExpiryBeforeCommitRollbackWholeBatch()
    {
        await Apply("DeliverySchema.sql");
        var authority = Authority(); var lease = (await authority.TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var batch = MakeBatch(lease, 1); await Allow(batch);
        using var cancel = new CancellationTokenSource();
        var cancelled = new SqlServerReliableConnectedDeviceLedger(authority, async (connection, transaction, l, keys, ct) =>
        {
            await Eligibility(connection, transaction, l, keys, ct);
            cancel.Cancel();
        }, 10);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.CreateAsync(lease, batch, cancel.Token));
        Assert.Equal(ReliableDeliveryLookupStatus.NotFound, (await Ledger(authority).LookupAsync(lease, batch[0].Key.DeliveryId, batch[0].Key.RecipientDeviceId, default)).Status);
        var shortAuthority = new SqlServerHostAuthority(ConnectionString, TimeSpan.FromSeconds(2), 10);
        var shortLease = (await shortAuthority.TryAcquireAsync(Guid.NewGuid(), Guid.NewGuid(), default))!;
        var expiring = MakeBatch(shortLease, 1); await Allow(expiring);
        var slow = new SqlServerReliableConnectedDeviceLedger(shortAuthority, async (connection, transaction, l, keys, ct) =>
        {
            await Eligibility(connection, transaction, l, keys, ct);
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }, 10);
        await Assert.ThrowsAsync<InvalidOperationException>(() => slow.CreateAsync(shortLease, expiring, default));
        var successor = (await authority.TryAcquireAsync(shortLease.Host.HubId, Guid.NewGuid(), default))!;
        Assert.Equal(ReliableDeliveryLookupStatus.NotFound, (await Ledger(authority).LookupAsync(successor, expiring[0].Key.DeliveryId, expiring[0].Key.RecipientDeviceId, default)).Status);
    }

    [Fact]
    public async Task TransactionalEligibilityLockBlocksRevocationUntilCommit()
    {
        await Apply("DeliverySchema.sql");
        var authority = Authority(); var lease = (await authority.TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var batch = MakeBatch(lease, 1); await Allow(batch);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = new SqlServerReliableConnectedDeviceLedger(authority, async (connection, transaction, l, keys, ct) =>
        {
            await Eligibility(connection, transaction, l, keys, ct);
            entered.SetResult();
            await proceed.Task.WaitAsync(ct);
        }, 10);
        var create = ledger.CreateAsync(lease, batch, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var revoke = Execute($"UPDATE dbo.Eligible SET Allowed=0 WHERE Recipient='{batch[0].Key.RecipientDeviceId}'");
            await Task.Delay(250);
            Assert.False(revoke.IsCompleted);
            proceed.TrySetResult();
            await create; await revoke;
            var next = MakeBatch(lease, 1); next[0] = next[0] with { Key = next[0].Key with { RecipientDeviceId = batch[0].Key.RecipientDeviceId } };
            await Assert.ThrowsAsync<InvalidOperationException>(() => Ledger(authority).CreateAsync(lease, next, default));
        }
        finally { proceed.TrySetResult(); await create; }
    }

    private static ReliableDeliveryEnvelope[] MakeBatch(ConnectedDeviceHostLease lease, int count)
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"message\":\"test\"}"); string hash = Convert.ToHexString(SHA256.HashData(payload)); Guid id = Guid.NewGuid();
        return Enumerable.Range(0, count).Select(_ => new ReliableDeliveryEnvelope(new(lease.Host.HubId, lease.Host.Epoch, lease.Host.DeviceId, Guid.NewGuid(), id, "test.v1", hash), payload.ToArray())).ToArray();
    }

    private static async Task Eligibility(SqlConnection connection, SqlTransaction transaction, ConnectedDeviceHostLease lease, IReadOnlyList<ReliableDeliveryKey> keys, CancellationToken ct)
    {
        foreach (var key in keys.OrderBy(k => k.RecipientDeviceId))
        {
            await using var command = new SqlCommand("SELECT Allowed FROM dbo.Eligible WITH (UPDLOCK, HOLDLOCK) WHERE Recipient=@recipient", connection, transaction) { CommandTimeout = 10 };
            command.Parameters.AddWithValue("@recipient", key.RecipientDeviceId);
            if (await command.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("Recipient not eligible.");
        }
    }

    private async Task Allow(IEnumerable<ReliableDeliveryEnvelope> batch)
    {
        foreach (var envelope in batch) await Execute($"INSERT dbo.Eligible VALUES ('{envelope.Key.RecipientDeviceId}',1)");
    }

    private async Task Apply(string file)
    {
        string sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file));
        foreach (string batch in sql.Replace("\r\n", "\n").Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries)) await Execute(batch);
    }

    private async Task Execute(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString); await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 10 }; await command.ExecuteNonQueryAsync();
    }
}
