using Microsoft.Data.SqlClient;
using TripleG3.P2P.Hubs;
using TripleG3.P2P.SqlServer;
using Xunit;

public sealed class SqlServerHostAuthorityTests : IAsyncLifetime
{
    private readonly string database = "P2P_Lease_Test_" + Guid.NewGuid().ToString("N");
    private const string Master = "Server=(localdb)\\MSSQLLocalDB;Database=master;Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private string ConnectionString => $"Server=(localdb)\\MSSQLLocalDB;Database={database};Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private bool created;
    private readonly Guid hub = Guid.NewGuid();
    private SqlServerHostAuthority Authority(int seconds = 60) => new(ConnectionString, TimeSpan.FromSeconds(seconds), 10);

    public async Task InitializeAsync()
    {
        await using var connection = new SqlConnection(Master);
        await connection.OpenAsync();
        await using (var command = new SqlCommand($"CREATE DATABASE [{database}]", connection) { CommandTimeout = 30 })
            await command.ExecuteNonQueryAsync();
        created = true;
        await using var target = new SqlConnection(ConnectionString);
        await target.OpenAsync();
        string schema = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "LeaseSchema.sql"));
        foreach (string batch in schema.Replace("\r\n", "\n").Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries))
        {
            await using var command = new SqlCommand(batch, target) { CommandTimeout = 10 };
            await command.ExecuteNonQueryAsync();
        }
        await using var setup = new SqlCommand("CREATE TABLE dbo.Work (Value int NOT NULL)", target) { CommandTimeout = 10 };
        await setup.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (!created) return;
        await using var connection = new SqlConnection(Master);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];", connection) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ConcurrentElectionReleaseAndRecreationPersistEpochAndRejectStaleCredentials()
    {
        var a = Authority(); var b = Authority();
        ConnectedDeviceHostLease?[] results = await Task.WhenAll(a.TryAcquireAsync(hub, Guid.NewGuid(), default), b.TryAcquireAsync(hub, Guid.NewGuid(), default));
        ConnectedDeviceHostLease winner = Assert.Single(results, x => x is not null)!;
        Assert.Equal(1, winner.Host.Epoch);
        Assert.Equal(winner.Host, await b.ReadAsync(hub, default));
        Assert.True(await a.RenewAsync(winner, default));
        var forged = winner with { Credential = Convert.ToBase64String(new byte[32]) };
        Assert.False(await b.RenewAsync(forged, default));
        await b.ReleaseAsync(forged, default);
        Assert.Equal(winner.Host, await a.ReadAsync(hub, default));
        await a.ReleaseAsync(winner, default);
        Assert.Null(await b.ReadAsync(hub, default));
        var next = await Authority().TryAcquireAsync(hub, Guid.NewGuid(), default);
        Assert.NotNull(next);
        Assert.Equal(2, next.Host.Epoch);
        await a.ReleaseAsync(winner, default);
        Assert.False(await a.RenewAsync(winner, default));
        Assert.Equal(next.Host, await b.ReadAsync(hub, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.ExecuteFencedAsync(winner, (_, _, _) => Task.FromResult(1)));
    }

    [Fact]
    public async Task LateAcquisitionThrowsEvenWhenDatabaseCommitted()
    {
        var delayed = new SqlServerHostAuthority(ConnectionString, TimeSpan.FromSeconds(60), 10, new DeadlineClock());
        await Assert.ThrowsAsync<InvalidOperationException>(() => delayed.TryAcquireAsync(hub, Guid.NewGuid(), default));
        var observer = Authority();
        var current = await observer.ReadAsync(hub, default);
        Assert.NotNull(current);
        Assert.Equal(1, current.Epoch);
        Assert.Null(await observer.TryAcquireAsync(hub, Guid.NewGuid(), default));
    }

    [Fact]
    public async Task LateRenewalThrowsEvenWhenDatabaseCommitted()
    {
        var normal = Authority();
        var lease = await normal.TryAcquireAsync(hub, Guid.NewGuid(), default);
        Assert.NotNull(lease);
        var delayed = new SqlServerHostAuthority(ConnectionString, TimeSpan.FromSeconds(60), 10, new DeadlineClock());
        await Assert.ThrowsAsync<InvalidOperationException>(() => delayed.RenewAsync(lease, default));
        Assert.Equal(lease.Host, await normal.ReadAsync(hub, default));
        await normal.ReleaseAsync(lease, default);
    }

    [Theory]
    [InlineData(60, 0)]
    [InlineData(3600, 1)]
    [InlineData(-1, 1)]
    public async Task ClockDiscontinuitiesRejectCommittedAcquisitionsAndRenewals(int wallSeconds, int monotonicSeconds)
    {
        var delayed = new SqlServerHostAuthority(ConnectionString, TimeSpan.FromSeconds(60), 10,
            new DeadlineClock(wallSeconds, monotonicSeconds));
        await Assert.ThrowsAsync<InvalidOperationException>(() => delayed.TryAcquireAsync(hub, Guid.NewGuid(), default));
        var observer = Authority();
        Assert.NotNull(await observer.ReadAsync(hub, default));

        Guid secondHub = Guid.NewGuid();
        var lease = await observer.TryAcquireAsync(secondHub, Guid.NewGuid(), default);
        Assert.NotNull(lease);
        var delayedRenewal = new SqlServerHostAuthority(ConnectionString, TimeSpan.FromSeconds(60), 10,
            new DeadlineClock(wallSeconds, monotonicSeconds));
        await Assert.ThrowsAsync<InvalidOperationException>(() => delayedRenewal.RenewAsync(lease, default));
        Assert.Equal(lease.Host, await observer.ReadAsync(secondHub, default));
    }

    private sealed class DeadlineClock(int wallSeconds = 0, int monotonicSeconds = 60) : TimeProvider
    {
        private int timestampCalls;
        private int wallCalls;
        private static readonly DateTimeOffset Start = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Increment(ref timestampCalls) == 1 ? 0 : TimeSpan.FromSeconds(monotonicSeconds).Ticks;
        public override DateTimeOffset GetUtcNow() => Interlocked.Increment(ref wallCalls) == 1 ? Start : Start.AddSeconds(wallSeconds);
    }

    [Fact]
    public async Task FencedWritesRollbackOnFailureAndExpirationAndReplacementWaits()
    {
        var a = Authority(5); var b = Authority();
        var old = await a.TryAcquireAsync(hub, Guid.NewGuid(), default);
        Assert.NotNull(old);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.ExecuteFencedAsync<int>(old, async (connection, transaction, ct) =>
        {
            await Insert(connection, transaction, ct);
            throw new InvalidOperationException("synthetic failure");
        }));
        Assert.Equal(0, await Count());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> work = a.ExecuteFencedAsync(old, async (connection, transaction, ct) =>
        {
            await Insert(connection, transaction, ct);
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return 42;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task<ConnectedDeviceHostLease?> acquire = b.TryAcquireAsync(hub, Guid.NewGuid(), default);
        await Task.Delay(5500);
        Assert.False(acquire.IsCompleted);
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => work);
        var next = await acquire.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(next);
        Assert.Equal(2, next.Host.Epoch);
        Assert.Equal(0, await Count());
        Assert.False(await a.RenewAsync(old, default));
        int result = await b.ExecuteFencedAsync(next, async (connection, transaction, ct) => { await Insert(connection, transaction, ct); return 42; });
        Assert.Equal(42, result);
        Assert.Equal(1, await Count());
    }

    [Fact]
    public void MalformedConnectionStringDoesNotExposeSecrets()
    {
        const string secret = "synthetic-sensitive-value";
        var error = Assert.Throws<ArgumentException>(() => new SqlServerHostAuthority($"Password={secret};UnknownKey={secret}", TimeSpan.FromSeconds(10)));
        Assert.DoesNotContain(secret, error.ToString());
    }

    [Fact]
    public async Task CancellationRollsBackAndDifferentHubsAreIndependent()
    {
        var authority = Authority();
        var lease = await authority.TryAcquireAsync(hub, Guid.NewGuid(), default);
        var other = await authority.TryAcquireAsync(Guid.NewGuid(), Guid.NewGuid(), default);
        Assert.NotNull(lease); Assert.NotNull(other);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => authority.ExecuteFencedAsync(lease, async (connection, transaction, ct) =>
        {
            await Insert(connection, transaction, ct);
            cancel.Cancel();
            return 1;
        }, cancel.Token));
        Assert.Equal(0, await Count());
        Assert.True(await authority.RenewAsync(other, default));
    }

    private static async Task Insert(SqlConnection connection, SqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new SqlCommand("INSERT dbo.Work VALUES (1)", connection, transaction) { CommandTimeout = 10 };
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<int> Count()
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT COUNT(*) FROM dbo.Work", connection) { CommandTimeout = 10 };
        return (int)(await command.ExecuteScalarAsync())!;
    }
}
