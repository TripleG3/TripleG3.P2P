using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using TripleG3.P2P.Hubs;
using TripleG3.P2P.SqlServer;
using Xunit;

public sealed class SqlServerReliablePeerRecipientTests : IAsyncLifetime
{
    private readonly string database = "P2P_Recipient_Test_" + Guid.NewGuid().ToString("N");
    private const string Master = "Server=(localdb)\\MSSQLLocalDB;Database=master;Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private string ConnectionString => $"Server=(localdb)\\MSSQLLocalDB;Database={database};Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private bool created;
    private readonly Guid hub = Guid.NewGuid();
    private SqlServerHostAuthority Authority() => new(ConnectionString, TimeSpan.FromSeconds(120), 10);

    public async Task InitializeAsync()
    {
        await Execute(Master, $"CREATE DATABASE [{database}]");
        created = true;
        await Migration("LeaseSchema.sql");
        await Migration("DeliverySchema.sql");
        await Migration("RecipientSchema.sql");
        await Execute(ConnectionString, "CREATE TABLE dbo.Eligible (Recipient uniqueidentifier NOT NULL PRIMARY KEY, Allowed bit NOT NULL); CREATE TABLE dbo.Applied (Delivery uniqueidentifier NOT NULL, Recipient uniqueidentifier NOT NULL, Value nvarchar(100) NOT NULL, PRIMARY KEY(Delivery,Recipient));");
    }

    public async Task DisposeAsync()
    {
        if (created) await Execute(Master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
    }

    private SqlServerReliablePeerRecipient<string, string> Recipient(ConnectedDeviceHostLease lease,
        Func<SqlConnection, SqlTransaction, ReliableDeliveryKey, string, CancellationToken, Task>? apply = null,
        Func<SqlConnection, SqlTransaction, ReliablePeerLink, ReliableDeliveryKey, bool, CancellationToken, Task>? eligibility = null) =>
        new(Authority(), lease, eligibility ?? Eligible, apply ?? Apply, 10);

    private static async Task Eligible(SqlConnection connection, SqlTransaction transaction, ReliablePeerLink link, ReliableDeliveryKey key, bool query, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT Allowed FROM dbo.Eligible WITH (UPDLOCK,HOLDLOCK) WHERE Recipient=@id", connection, transaction) { CommandTimeout = 10 };
        cmd.Parameters.AddWithValue("@id", link.RecipientDeviceId);
        if (await cmd.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("Ineligible link.");
    }

    private static async Task Apply(SqlConnection connection, SqlTransaction transaction, ReliableDeliveryKey key, string value, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("INSERT dbo.Applied VALUES (@id,@recipient,@value)", connection, transaction) { CommandTimeout = 10 };
        cmd.Parameters.AddWithValue("@id", key.DeliveryId); cmd.Parameters.AddWithValue("@recipient", key.RecipientDeviceId); cmd.Parameters.AddWithValue("@value", value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static ReliablePeerLink Link(ConnectedDeviceHostLease lease, Guid recipient) => new(lease.Host.HubId, lease.Host.Epoch, lease.Host.DeviceId, recipient, Guid.NewGuid());
    private static ReliableDeliveryKey Key(ReliablePeerLink link, Guid id) => new(link.HubId, link.Epoch, link.HostDeviceId, link.RecipientDeviceId, id, "test.v1", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("payload"))));
    private static Task<ReliableDeliveryReceipt?> Send(SqlServerReliablePeerRecipient<string, string> recipient, ReliablePeerLink link, ReliableDeliveryKey key, string value = "value", CancellationToken ct = default) =>
        recipient.ExecuteDestinationAsync(link, key, false, async token => await recipient.ApplyAsync(key, value, token), ct);
    private static Task<ReliableDeliveryReceipt?> Query(SqlServerReliablePeerRecipient<string, string> recipient, ReliablePeerLink link, ReliableDeliveryKey key) =>
        recipient.ExecuteDestinationAsync(link, key, true, token => recipient.QueryAsync(key, token), default);

    [Fact]
    public async Task ThirtyRecipientsDeduplicateAndSurviveNewEpochAndProviderRestart()
    {
        var authority = Authority(); var lease = (await authority.TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var id = Guid.NewGuid(); var keys = new List<ReliableDeliveryKey>();
        for (int i = 0; i < 30; i++)
        {
            var link = Link(lease, Guid.NewGuid()); var key = Key(link, id); keys.Add(key);
            await Execute(ConnectionString, $"INSERT dbo.Eligible VALUES ('{key.RecipientDeviceId}',1)");
            var first = await Send(Recipient(lease), link, key);
            Assert.Equal(key, first!.Key);
            Assert.Equal(first, await Send(Recipient(lease), link, key));
        }
        Assert.Equal(30, await Count("dbo.Applied")); Assert.Equal(30, await Count("p2p.ReliableRecipientReceipt"));
        var old = Recipient(lease); await authority.ReleaseAsync(lease, default);
        var next = (await Authority().TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        foreach (var key in keys)
        {
            var currentLink = Link(next, key.RecipientDeviceId);
            Assert.Equal(key, (await Query(Recipient(next), currentLink, key))!.Key);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Query(old, Link(lease, key.RecipientDeviceId), key));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => Send(Recipient(next), Link(next, keys[0].RecipientDeviceId), keys[0]));
        Assert.Null(await Query(Recipient(next), Link(next, keys[0].RecipientDeviceId), keys[0] with { DeliveryId = Guid.NewGuid() }));
    }

    [Fact]
    public async Task ConflictsRollbackFailuresAndOnlyTransactionCanReturnReceipt()
    {
        var lease = (await Authority().TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var link = Link(lease, Guid.NewGuid()); var key = Key(link, Guid.NewGuid());
        await Execute(ConnectionString, $"INSERT dbo.Eligible VALUES ('{link.RecipientDeviceId}',1)");
        var failing = Recipient(lease, async (c,t,k,v,ct) => { await Apply(c,t,k,v,ct); throw new InvalidOperationException("fail"); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(failing, link, key));
        Assert.Equal(0, await Count("dbo.Applied")); Assert.Equal(0, await Count("p2p.ReliableRecipientReceipt"));
        var recipient = Recipient(lease);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recipient.ApplyAsync(key, "outside", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => recipient.ExecuteDestinationAsync(link, key, false, _ => Task.FromResult<ReliableDeliveryReceipt?>(new(key)), default));
        await Send(recipient, link, key);
        foreach (var conflict in new[] { key with { Contract = "different" }, key with { Sha256 = new string('A',64) }, key with { OriginEpoch = key.OriginEpoch + 1 }, key with { SenderDeviceId = Guid.NewGuid() } })
            await Assert.ThrowsAnyAsync<Exception>(() => Query(recipient, link, conflict));
        Assert.Equal(1, await Count("dbo.Applied")); Assert.Equal(1, await Count("p2p.ReliableRecipientReceipt"));
    }

    [Fact]
    public async Task EligibilityLockSerializesRevocationAndDeniesSubsequentRead()
    {
        var lease = (await Authority().TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var link = Link(lease, Guid.NewGuid()); var key = Key(link, Guid.NewGuid());
        await Execute(ConnectionString, $"INSERT dbo.Eligible VALUES ('{link.RecipientDeviceId}',1)");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recipient = Recipient(lease, eligibility: async (c,t,l,k,q,ct) => { await Eligible(c,t,l,k,q,ct); entered.TrySetResult(); await release.Task.WaitAsync(ct); });
        var send = Send(recipient, link, key);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var revoke = Execute(ConnectionString, $"UPDATE dbo.Eligible SET Allowed=0 WHERE Recipient='{link.RecipientDeviceId}'");
            await Task.Delay(250); Assert.False(revoke.IsCompleted);
            release.TrySetResult(); await send; await revoke;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Query(Recipient(lease), link, key));
        }
        finally { release.TrySetResult(); await send; }
    }

    [Fact]
    public async Task CancellationRollsBackAndCapturedContextCannotBeReused()
    {
        var lease = (await Authority().TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var link = Link(lease, Guid.NewGuid()); var key = Key(link, Guid.NewGuid());
        await Execute(ConnectionString, $"INSERT dbo.Eligible VALUES ('{link.RecipientDeviceId}',1)");
        using var cancel = new CancellationTokenSource();
        var recipient = Recipient(lease, async (c,t,k,v,ct) => { await Apply(c,t,k,v,ct); cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(recipient, link, key, ct: cancel.Token));
        Assert.Equal(0, await Count("dbo.Applied")); Assert.Equal(0, await Count("p2p.ReliableRecipientReceipt"));
        var good = Recipient(lease); var captured = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await good.ExecuteDestinationAsync(link, key, false, async ct =>
        {
            var late = Task.Run(async () => { await release.Task; await good.ApplyAsync(key, "late", default); });
            captured.SetResult(late);
            return await good.ApplyAsync(key, "value", ct);
        }, default);
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await await captured.Task);
        Assert.Equal(1, await Count("dbo.Applied"));
    }

    [Fact]
    public async Task CaughtRepeatedReceiverInvocationRollsBack()
    {
        var lease = (await Authority().TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var link = Link(lease, Guid.NewGuid()); var key = Key(link, Guid.NewGuid());
        await Execute(ConnectionString, $"INSERT dbo.Eligible VALUES ('{link.RecipientDeviceId}',1)");
        var recipient = Recipient(lease);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recipient.ExecuteDestinationAsync(link, key, false, async ct =>
        {
            var receipt = await recipient.ApplyAsync(key, "value", ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => recipient.ApplyAsync(key, "again", ct));
            return receipt;
        }, default));
        Assert.Equal(0, await Count("dbo.Applied"));
        Assert.Equal(0, await Count("p2p.ReliableRecipientReceipt"));
    }

    [Fact]
    public async Task EligibilityCannotReenterRecipientTransactionOrReceiver()
    {
        var lease = (await Authority().TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var link = Link(lease, Guid.NewGuid()); var key = Key(link, Guid.NewGuid());
        await Execute(ConnectionString, $"INSERT dbo.Eligible VALUES ('{link.RecipientDeviceId}',1)");
        SqlServerReliablePeerRecipient<string, string>? recipient = null;
        recipient = Recipient(lease, eligibility: async (c, t, l, k, q, ct) =>
        {
            await Eligible(c, t, l, k, q, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => recipient!.ApplyAsync(k, "early", ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => recipient!.ExecuteDestinationAsync(l, k, false, _ => Task.FromResult<ReliableDeliveryReceipt?>(null), ct));
        });
        Assert.Equal(key, (await Send(recipient, link, key))!.Key);
        Assert.Equal(1, await Count("dbo.Applied"));
    }

    [Fact]
    public async Task ReceiptRemainsProvisionalUntilLeaseFenceCommits()
    {
        var authority = Authority();
        var lease = (await authority.TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var link = Link(lease, Guid.NewGuid()); var key = Key(link, Guid.NewGuid());
        await Execute(ConnectionString, $"INSERT dbo.Eligible VALUES ('{link.RecipientDeviceId}',1)");
        var recipient = Recipient(lease);
        var provisional = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = recipient.ExecuteDestinationAsync(link, key, false, async ct =>
        {
            var receipt = await recipient.ApplyAsync(key, "value", ct);
            provisional.TrySetResult();
            await release.Task.WaitAsync(ct);
            return receipt;
        }, default);
        try
        {
            await provisional.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(attempt.IsCompleted);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(key, (await attempt)!.Key);
        Assert.Equal(1, await Count("dbo.Applied"));
        Assert.Equal(1, await Count("p2p.ReliableRecipientReceipt"));
    }

    [Fact]
    public async Task DetachedInFlightReceiverCannotCommitPrematureResult()
    {
        var lease = (await Authority().TryAcquireAsync(hub, Guid.NewGuid(), default))!;
        var link = Link(lease, Guid.NewGuid()); var key = Key(link, Guid.NewGuid());
        await Execute(ConnectionString, $"INSERT dbo.Eligible VALUES ('{link.RecipientDeviceId}',1)");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recipient = Recipient(lease, async (c, t, k, v, ct) =>
        {
            await Apply(c, t, k, v, ct);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        });
        var attempt = recipient.ExecuteDestinationAsync(link, key, false, async ct =>
        {
            _ = recipient.ApplyAsync(key, "value", ct);
            await entered.Task.WaitAsync(ct);
            return new ReliableDeliveryReceipt(key);
        }, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
            Assert.False(attempt.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => attempt);
        Assert.Equal(0, await Count("dbo.Applied"));
        Assert.Equal(0, await Count("p2p.ReliableRecipientReceipt"));
    }

    private async Task<int> Count(string table)
    {
        await using var c = new SqlConnection(ConnectionString); await c.OpenAsync();
        await using var cmd = new SqlCommand($"SELECT COUNT(*) FROM {table}", c) { CommandTimeout = 10 };
        return (int)(await cmd.ExecuteScalarAsync())!;
    }
    private async Task Migration(string file)
    {
        string sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file));
        foreach (var batch in sql.Replace("\r\n", "\n").Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries)) await Execute(ConnectionString, batch);
    }
    private static async Task Execute(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 30 }; await cmd.ExecuteNonQueryAsync();
    }
}
