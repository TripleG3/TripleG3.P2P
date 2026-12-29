namespace TripleG3.P2P.SqlServer;

using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using TripleG3.P2P.Hubs;

/// <summary>SQL Server-backed lease authority for trusted server-side use only.</summary>
public sealed class SqlServerHostAuthority : IConnectedDeviceHostAuthority
{
    private readonly string connectionString;
    private readonly int durationSeconds;
    private readonly int commandTimeoutSeconds;
    private readonly TimeProvider timeProvider;

    public SqlServerHostAuthority(string connectionString, TimeSpan leaseDuration, int commandTimeoutSeconds = 30)
        : this(connectionString, leaseDuration, commandTimeoutSeconds, TimeProvider.System) { }

    internal SqlServerHostAuthority(string connectionString, TimeSpan leaseDuration, int commandTimeoutSeconds, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (leaseDuration.TotalSeconds < 1 || leaseDuration.TotalSeconds > int.MaxValue ||
            leaseDuration.TotalSeconds != Math.Truncate(leaseDuration.TotalSeconds))
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        if (commandTimeoutSeconds is < 1 or > 540) throw new ArgumentOutOfRangeException(nameof(commandTimeoutSeconds));
        SqlConnectionStringBuilder builder;
        try { builder = new SqlConnectionStringBuilder(connectionString); }
        catch (ArgumentException) { throw new ArgumentException("Invalid SQL connection configuration.", nameof(connectionString)); }
        if (builder.ConnectTimeout is < 1 or > 540) throw new ArgumentException("A bounded SQL connection timeout is required.", nameof(connectionString));
        // Authority transactions must commit independently of an ambient TransactionScope.
        builder.Enlist = false;
        this.connectionString = builder.ConnectionString;
        this.timeProvider = timeProvider;
        durationSeconds = (int)leaseDuration.TotalSeconds;
        this.commandTimeoutSeconds = commandTimeoutSeconds;
    }

    public async Task<ConnectedDeviceHost?> ReadAsync(Guid hubId, CancellationToken cancellationToken)
    {
        ValidateId(hubId, nameof(hubId));
        return await InTransactionAsync(async (connection, transaction, ct) =>
        {
            await LockAsync(connection, transaction, hubId, ct).ConfigureAwait(false);
            await using var command = Command(connection, transaction, "SELECT DeviceId, Epoch FROM p2p.HostLease WHERE HubId=@hub AND ExpiresUtc > SYSUTCDATETIME();");
            command.Parameters.Add("@hub", SqlDbType.UniqueIdentifier).Value = hubId;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false)
                ? new ConnectedDeviceHost(hubId, reader.GetGuid(0), reader.GetInt64(1)) : null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConnectedDeviceHostLease?> TryAcquireAsync(Guid hubId, Guid deviceId, CancellationToken cancellationToken)
    {
        ValidateId(hubId, nameof(hubId));
        ValidateId(deviceId, nameof(deviceId));
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        string credential = Convert.ToBase64String(secret);
        byte[] hash = SHA256.HashData(secret);
        CryptographicOperations.ZeroMemory(secret);
        var started = StartDeadline();
        ConnectedDeviceHostLease? lease = await InTransactionAsync(async (connection, transaction, ct) =>
        {
            bool exists = await LockAsync(connection, transaction, hubId, ct).ConfigureAwait(false);
            string sql = exists
                ? "UPDATE p2p.HostLease SET Epoch=Epoch+1, DeviceId=@device, CredentialHash=@hash, ExpiresUtc=DATEADD(second,@duration,SYSUTCDATETIME()) OUTPUT inserted.Epoch WHERE HubId=@hub AND (DeviceId IS NULL OR ExpiresUtc <= SYSUTCDATETIME());"
                : "INSERT INTO p2p.HostLease (HubId, Epoch, DeviceId, CredentialHash, ExpiresUtc) OUTPUT inserted.Epoch VALUES (@hub, 1, @device, @hash, DATEADD(second,@duration,SYSUTCDATETIME()));";
            await using var command = Command(connection, transaction, sql);
            command.Parameters.Add("@hub", SqlDbType.UniqueIdentifier).Value = hubId;
            command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = deviceId;
            command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
            command.Parameters.Add("@duration", SqlDbType.Int).Value = durationSeconds;
            object? epoch = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return epoch is long value ? new ConnectedDeviceHostLease(new(hubId, deviceId, value), credential, CancellationToken.None) : null;
        }, cancellationToken).ConfigureAwait(false);
        if (lease is not null && DeadlineElapsed(started))
            throw new InvalidOperationException("Lease acquisition completed too late; the committed outcome is uncertain and must not be used.");
        return lease;
    }

    public Task<bool> RenewAsync(ConnectedDeviceHostLease lease, CancellationToken cancellationToken) =>
        ChangeAsync(lease, true, cancellationToken);

    public async Task ReleaseAsync(ConnectedDeviceHostLease lease, CancellationToken cancellationToken) =>
        _ = await ChangeAsync(lease, false, cancellationToken).ConfigureAwait(false);

    private async Task<bool> ChangeAsync(ConnectedDeviceHostLease lease, bool renew, CancellationToken cancellationToken)
    {
        byte[] hash = CredentialHash(lease);
        var started = StartDeadline();
        bool changed = await InTransactionAsync(async (connection, transaction, ct) =>
        {
            await LockAsync(connection, transaction, lease.Host.HubId, ct).ConfigureAwait(false);
            string update = renew ? "ExpiresUtc=DATEADD(second,@duration,SYSUTCDATETIME())" : "DeviceId=NULL, CredentialHash=NULL, ExpiresUtc=NULL";
            await using var command = Command(connection, transaction, $"UPDATE p2p.HostLease SET {update} WHERE HubId=@hub AND DeviceId=@device AND Epoch=@epoch AND CredentialHash=@hash AND ExpiresUtc > SYSUTCDATETIME();");
            AddFence(command, lease, hash);
            if (renew) command.Parameters.Add("@duration", SqlDbType.Int).Value = durationSeconds;
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }, cancellationToken).ConfigureAwait(false);
        if (renew && changed && DeadlineElapsed(started))
            throw new InvalidOperationException("Lease renewal completed too late; the committed outcome is uncertain and must not be used.");
        return changed;
    }

    private (long Timestamp, DateTimeOffset Utc) StartDeadline()
    {
        DateTimeOffset utc = timeProvider.GetUtcNow();
        return (timeProvider.GetTimestamp(), utc);
    }

    private bool DeadlineElapsed((long Timestamp, DateTimeOffset Utc) started)
    {
        TimeSpan elapsed = timeProvider.GetElapsedTime(started.Timestamp);
        DateTimeOffset now = timeProvider.GetUtcNow();
        return now < started.Utc || elapsed < TimeSpan.Zero ||
            now - started.Utc >= TimeSpan.FromSeconds(durationSeconds) ||
            elapsed >= TimeSpan.FromSeconds(durationSeconds);
    }

    /// <summary>Executes trusted database-only work under the lease row lock and rechecks expiry before commit.</summary>
    /// <remarks>The callback is privileged: committing, rolling back or disposing its transaction or connection,
    /// changing lease rows, or performing work outside this transaction bypasses this guarantee. Never pass untrusted code.</remarks>
    public async Task<T> ExecuteFencedAsync<T>(ConnectedDeviceHostLease lease,
        Func<SqlConnection, SqlTransaction, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        byte[] hash = CredentialHash(lease);
        return await InTransactionAsync(async (connection, transaction, ct) =>
        {
            await LockAsync(connection, transaction, lease.Host.HubId, ct).ConfigureAwait(false);
            await EnsureCurrentAsync(connection, transaction, lease, hash, ct).ConfigureAwait(false);
            T result = await work(connection, transaction, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await EnsureCurrentAsync(connection, transaction, lease, hash, ct).ConfigureAwait(false);
            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureCurrentAsync(SqlConnection connection, SqlTransaction transaction, ConnectedDeviceHostLease lease, byte[] hash, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, "SELECT 1 FROM p2p.HostLease WHERE HubId=@hub AND DeviceId=@device AND Epoch=@epoch AND CredentialHash=@hash AND ExpiresUtc > SYSUTCDATETIME();");
        AddFence(command, lease, hash);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
            throw new InvalidOperationException("The lease is not current.");
    }

    private async Task<bool> LockAsync(SqlConnection connection, SqlTransaction transaction, Guid hubId, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, "SELECT Epoch FROM p2p.HostLease WITH (UPDLOCK, HOLDLOCK) WHERE HubId=@hub;");
        command.Parameters.Add("@hub", SqlDbType.UniqueIdentifier).Value = hubId;
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private async Task<T> InTransactionAsync<T>(Func<SqlConnection, SqlTransaction, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        T result = await operation(connection, transaction, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private SqlCommand Command(SqlConnection connection, SqlTransaction transaction, string sql) =>
        new(sql, connection, transaction) { CommandTimeout = commandTimeoutSeconds };

    private static void AddFence(SqlCommand command, ConnectedDeviceHostLease lease, byte[] hash)
    {
        command.Parameters.Add("@hub", SqlDbType.UniqueIdentifier).Value = lease.Host.HubId;
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = lease.Host.DeviceId;
        command.Parameters.Add("@epoch", SqlDbType.BigInt).Value = lease.Host.Epoch;
        command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
    }

    private static byte[] CredentialHash(ConnectedDeviceHostLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(lease.Host);
        ValidateId(lease.Host.HubId, nameof(lease));
        ValidateId(lease.Host.DeviceId, nameof(lease));
        if (lease.Host.Epoch <= 0) throw new ArgumentException("Invalid lease.", nameof(lease));
        byte[] bytes;
        try { bytes = Convert.FromBase64String(lease.Credential); }
        catch (Exception ex) when (ex is FormatException or ArgumentNullException) { throw new ArgumentException("Invalid lease credential.", nameof(lease)); }
        if (bytes.Length != 32 || Convert.ToBase64String(bytes) != lease.Credential)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new ArgumentException("Invalid lease credential.", nameof(lease));
        }
        byte[] hash = SHA256.HashData(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        return hash;
    }

    private static void ValidateId(Guid id, string name)
    {
        if (id == Guid.Empty) throw new ArgumentException("ID must not be empty.", name);
    }
}
