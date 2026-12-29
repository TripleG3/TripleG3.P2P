using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Data.SqlClient;
using TripleG3.P2P.Hubs;
using TripleG3.P2P.SqlServer;
using TripleG3.P2P.Transfer;
using Xunit;

public sealed class ReliableDeliveryEndToEndTests : IAsyncLifetime
{
    private const string Master = "Server=(localdb)\\MSSQLLocalDB;Database=master;Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private readonly string database = "P2P_EndToEnd_" + Guid.NewGuid().ToString("N");
    private bool created;
    private string ConnectionString => $"Server=(localdb)\\MSSQLLocalDB;Database={database};Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private SqlServerHostAuthority Authority() => new(ConnectionString, TimeSpan.FromSeconds(120), 10);
    private sealed record Message(string Text);
    private static readonly JsonTypeInfo<Message> Json = (JsonTypeInfo<Message>)new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() }.GetTypeInfo(typeof(Message));

    public async Task InitializeAsync()
    {
        await using var master = new SqlConnection(Master);
        await master.OpenAsync();
        await using (var command = new SqlCommand($"CREATE DATABASE [{database}]", master) { CommandTimeout = 30 })
            await command.ExecuteNonQueryAsync();
        created = true;
        try
        {
            await ApplySchema("LeaseSchema.sql");
            await ApplySchema("DeliverySchema.sql");
            await ApplySchema("RecipientSchema.sql");
            await Execute("CREATE TABLE dbo.Applied (DeliveryId uniqueidentifier NOT NULL PRIMARY KEY, Value nvarchar(256) NOT NULL); CREATE TABLE dbo.Eligible (Recipient uniqueidentifier NOT NULL PRIMARY KEY)");
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        if (!created) return;
        await using var master = new SqlConnection(Master);
        await master.OpenAsync();
        await using var command = new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]", master) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync();
        created = false;
    }

    [Fact]
    public async Task LostReplyReconnectAndNewEpochReconcileActualTransactionalReceipt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        using var hub = new ConnectedDeviceHub<string, string, string>(Guid.NewGuid());
        var oldHost = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        var recipient = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        var offline = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(oldHost, "host", "host");
        hub.Connect(recipient, "recipient", "recipient");
        hub.Connect(offline, "offline", "offline");
        var authority = Authority();
        var lease = (await authority.TryAcquireAsync(hub.Snapshot.HubId, oldHost.DeviceId, ct))!;
        await Execute($"INSERT dbo.Eligible VALUES ('{recipient.DeviceId}'), ('{offline.DeviceId}')");
        var ledger = new SqlServerReliableConnectedDeviceLedger(authority, async (connection, transaction, _, keys, token) =>
        {
            foreach (var item in keys.OrderBy(k => k.RecipientDeviceId))
            {
                await using var command = new SqlCommand("SELECT 1 FROM dbo.Eligible WITH (UPDLOCK,HOLDLOCK) WHERE Recipient=@recipient", connection, transaction) { CommandTimeout = 10 };
                command.Parameters.AddWithValue("@recipient", item.RecipientDeviceId);
                if (await command.ExecuteScalarAsync(token) is null) throw new InvalidOperationException("Recipient is not eligible.");
            }
        }, 10);
        var link = new ReliablePeerLink(hub.Snapshot.HubId, lease.Host.Epoch, oldHost.DeviceId, recipient.DeviceId, recipient.ConnectionId);
        var store = Recipient(authority, lease, link);
        ReliableDeliveryKey key, offlineKey;
        await using (var pair = await Pair.CreateAsync(link, store, ct))
        {
            var owner = new ReliableConnectedDeviceDelivery<string, string, string>(hub, lease, ledger, pair.Client);
            var keys = await owner.CreateBroadcastAsync(oldHost, Guid.NewGuid(), "test.v1", new Message("durable"), Json, ct);
            key = Assert.Single(keys, k => k.RecipientDeviceId == recipient.DeviceId);
            offlineKey = Assert.Single(keys, k => k.RecipientDeviceId == offline.DeviceId);
            hub.Disconnect(offline);
            Assert.Equal(ReliableDeliveryAttempt.Stale, await owner.AttemptAsync(oldHost, offlineKey, false, ct));
            Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await ledger.LookupAsync(lease, offlineKey.DeliveryId, offlineKey.RecipientDeviceId, ct)).Status);
            pair.ExpectedRecipientFailure = typeof(IOException);
            pair.Fence.DropAfterCommit = true;
            Assert.Equal(ReliableDeliveryAttempt.Uncertain, await owner.AttemptAsync(oldHost, key, false, ct));
            Assert.Equal(1, await AppliedCount());
            Assert.Equal(1, await ReceiptCount());
            Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await ledger.LookupAsync(lease, key.DeliveryId, key.RecipientDeviceId, ct)).Status);
        }
        // Retry the exact envelope over a new link before migration; SQL deduplication must not reapply it.
        await using (var retry = await Pair.CreateAsync(link, Recipient(Authority(), lease, link), ct))
        {
            var pending = await ledger.LookupAsync(lease, key.DeliveryId, key.RecipientDeviceId, ct);
            var route = hub.RouteTo(oldHost, recipient.DeviceId, key.DeliveryId).Recipients.Single();
            Assert.Equal(key, (await retry.Client.SendAsync(lease, route, pending.Envelope!, ct))!.Key);
            Assert.Equal(1, await AppliedCount());
            Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await ledger.LookupAsync(lease, key.DeliveryId, key.RecipientDeviceId, ct)).Status);
        }
        await authority.ReleaseAsync(lease, ct);
        var nextHost = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(nextHost, "new-host", "new-host");
        hub.Disconnect(recipient);
        recipient = new DeviceConnection(recipient.DeviceId, Guid.NewGuid());
        hub.Connect(recipient, "recipient", "reconnected");
        var nextLease = (await Authority().TryAcquireAsync(hub.Snapshot.HubId, nextHost.DeviceId, ct))!;
        Assert.True(nextLease.Host.Epoch > lease.Host.Epoch);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.LookupAsync(lease, key.DeliveryId, key.RecipientDeviceId, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.AcknowledgeAsync(lease, new(key), ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ExecuteDestinationAsync(link, key, true, token => store.QueryAsync(key, token), ct));
        var nextLink = new ReliablePeerLink(hub.Snapshot.HubId, nextLease.Host.Epoch, nextHost.DeviceId, recipient.DeviceId, recipient.ConnectionId);
        var nextStore = Recipient(Authority(), nextLease, nextLink);
        await using var next = await Pair.CreateAsync(nextLink, nextStore, ct);
        var recovered = new ReliableConnectedDeviceDelivery<string, string, string>(hub, nextLease, ledger, next.Client);
        Assert.Equal(ReliableDeliveryAttempt.Stale, await recovered.AttemptAsync(nextHost, key, false, ct));
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await recovered.AttemptAsync(nextHost, key, true, ct));
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await recovered.AttemptAsync(nextHost, key, true, ct));
        Assert.Equal(key, (await ledger.LookupAsync(nextLease, key.DeliveryId, key.RecipientDeviceId, ct)).Receipt!.Key);
        Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await ledger.LookupAsync(nextLease, offlineKey.DeliveryId, offlineKey.RecipientDeviceId, ct)).Status);
        Assert.Equal(1, await AppliedCount());
        Assert.Equal("durable", await AppliedValue(key.DeliveryId));
    }

    [Fact]
    public async Task RecipientReceiptFailureRollsBackApplicationAndSenderRemainsPending()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        using var hub = new ConnectedDeviceHub<string, string, string>(Guid.NewGuid());
        var sender = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        var target = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(sender, "host", "host");
        hub.Connect(target, "recipient", "recipient");
        var authority = Authority();
        var lease = (await authority.TryAcquireAsync(hub.Snapshot.HubId, sender.DeviceId, ct))!;
        var ledger = new SqlServerReliableConnectedDeviceLedger(authority, (_, _, _, _, _) => Task.CompletedTask, 10);
        var link = new ReliablePeerLink(hub.Snapshot.HubId, lease.Host.Epoch, sender.DeviceId, target.DeviceId, target.ConnectionId);
        await Execute("CREATE TRIGGER p2p.FailReceipt ON p2p.ReliableRecipientReceipt AFTER INSERT AS THROW 51000, 'synthetic receipt failure', 1");
        ReliableDeliveryKey key;
        await using (var pair = await Pair.CreateAsync(link, Recipient(authority, lease, link), ct))
        {
            pair.ExpectedRecipientFailure = typeof(SqlException);
            var owner = new ReliableConnectedDeviceDelivery<string, string, string>(hub, lease, ledger, pair.Client);
            key = await owner.CreateToAsync(sender, target.DeviceId, Guid.NewGuid(), "test.v1", new Message("rollback"), Json, ct);
            Assert.Equal(ReliableDeliveryAttempt.Uncertain, await owner.AttemptAsync(sender, key, false, ct));
            Assert.Equal(0, await AppliedCount());
            Assert.Equal(0, await ReceiptCount());
            Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await ledger.LookupAsync(lease, key.DeliveryId, target.DeviceId, ct)).Status);
        }
        await Execute("DROP TRIGGER p2p.FailReceipt");
        await using var retry = await Pair.CreateAsync(link, Recipient(Authority(), lease, link), ct);
        var recovered = new ReliableConnectedDeviceDelivery<string, string, string>(hub, lease, ledger, retry.Client);
        Assert.Equal(ReliableDeliveryAttempt.Pending, await recovered.AttemptAsync(sender, key, true, ct));
        Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await recovered.AttemptAsync(sender, key, false, ct));
        Assert.Equal(1, await AppliedCount());
        Assert.Equal(1, await ReceiptCount());
        Assert.Equal(key, (await ledger.LookupAsync(lease, key.DeliveryId, target.DeviceId, ct)).Receipt!.Key);
    }

    // The service holds the lease credential locally; this loopback fixture is not a remote device authority.
    private SqlServerReliablePeerRecipient<Message, string> Recipient(SqlServerHostAuthority authority, ConnectedDeviceHostLease lease, ReliablePeerLink expected) =>
        new(authority, lease, (connection, transaction, link, key, query, ct) =>
        {
            if (link != expected || key.HubId != expected.HubId || key.RecipientDeviceId != expected.RecipientDeviceId)
                throw new InvalidOperationException("Unexpected fixture link.");
            return Task.CompletedTask;
        }, async (connection, transaction, key, value, ct) =>
        {
            await using var command = new SqlCommand("INSERT dbo.Applied (DeliveryId, Value) VALUES (@id, @value)", connection, transaction) { CommandTimeout = 10 };
            command.Parameters.AddWithValue("@id", key.DeliveryId);
            command.Parameters.AddWithValue("@value", value.Text);
            await command.ExecuteNonQueryAsync(ct);
        }, 10);

    private async Task<string?> AppliedValue(Guid deliveryId)
    {
        await using var connection = new SqlConnection(ConnectionString); await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT Value FROM dbo.Applied WHERE DeliveryId=@id", connection) { CommandTimeout = 10 };
        command.Parameters.AddWithValue("@id", deliveryId);
        return (string?)await command.ExecuteScalarAsync();
    }

    private Task<int> AppliedCount() => Count("dbo.Applied");
    private Task<int> ReceiptCount() => Count("p2p.ReliableRecipientReceipt");
    private async Task<int> Count(string table)
    {
        await using var connection = new SqlConnection(ConnectionString); await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT COUNT(*) FROM {table}", connection) { CommandTimeout = 10 };
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private async Task ApplySchema(string file)
    {
        var path = Path.Combine(AppContext.BaseDirectory, file);
        if (!File.Exists(path)) path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "TripleG3.P2P.SqlServer", file));
        var sql = await File.ReadAllTextAsync(path);
        foreach (var batch in sql.Replace("\r\n", "\n").Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries)) await Execute(batch);
    }

    private async Task Execute(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString); await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 10 }; await command.ExecuteNonQueryAsync();
    }

    private sealed class Fence(SqlServerReliablePeerRecipient<Message, string> recipient) : IReliablePeerFence<string>
    {
        public bool DropAfterCommit;
        public Task ExecuteSendAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<string> route, Func<CancellationToken, Task> send, CancellationToken token) => send(token);
        public async Task<ReliableDeliveryReceipt?> ExecuteDestinationAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly, Func<CancellationToken, Task<ReliableDeliveryReceipt?>> operation, CancellationToken token)
        {
            var receipt = await recipient.ExecuteDestinationAsync(link, key, queryOnly, operation, token);
            if (DropAfterCommit) throw new IOException("Synthetic lost reply after durable commit.");
            return receipt;
        }
    }

    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }

    private sealed class Pair(TcpListener listener, TcpClient a, TcpClient b, X509Certificate2 certificate, ReliablePeerControlTransport<string> client, ReliablePeerControlRecipient<Message, string> recipient, Fence fence) : IAsyncDisposable
    {
        public ReliablePeerControlTransport<string> Client => client;
        public Fence Fence => fence;
        public Type? ExpectedRecipientFailure { get; set; }
        public static async Task<Pair> CreateAsync(ReliablePeerLink link, SqlServerReliablePeerRecipient<Message, string> store, CancellationToken token)
        {
            X509Certificate2? certificate = null;
            TcpListener? listener = null;
            TcpClient? a = null, b = null;
            SslStream? aTls = null, bTls = null;
            Task<ExperimentalPeerControlSession>? left = null, right = null;
            ReliablePeerControlRecipient<Message, string>? receiver = null;
            ReliablePeerControlTransport<string>? client = null;
            try
            {
                using RSA key = RSA.Create(2048);
                var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
                certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
                listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
                a = new TcpClient(); await a.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
                b = await listener.AcceptTcpClientAsync(token);
                aTls = new SslStream(a.GetStream(), false, (_, cert, _, _) => cert is not null && cert.GetRawCertData().SequenceEqual(certificate.RawData));
                bTls = new SslStream(b.GetStream(), false, (_, cert, _, _) => cert is not null && cert.GetRawCertData().SequenceEqual(certificate.RawData));
                await Task.WhenAll(aTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate } }, token), bTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, token));
                var id = Guid.NewGuid();
                PeerTransferSessionOptions Options(string local, string remote) => new(id, local, remote, "fixture") { Authorizer = new Allow() };
                ValueTask<bool> Validate(PeerTransferSessionHello hello, ReadOnlyMemory<byte> cert, CancellationToken ct) => ValueTask.FromResult(cert.Span.SequenceEqual(certificate.RawData));
                left = ExperimentalPeerControlSession.ConnectAsync(aTls, Options("host", "recipient"), Validate, maximumInboundControlBytes: 4096, cancellationToken: token);
                right = ExperimentalPeerControlSession.AcceptAsync(bTls, Options("recipient", "host"), Validate, maximumInboundControlBytes: 4096, cancellationToken: token);
                await Task.WhenAll(left, right);
                var fence = new Fence(store);
                receiver = new ReliablePeerControlRecipient<Message, string>(await right, link, fence, store, store, "test.v1", Json, TimeSpan.FromSeconds(5));
                client = new ReliablePeerControlTransport<string>(await left, link, fence, TimeSpan.FromSeconds(5));
                return new(listener, a, b, certificate, client, receiver, fence);
            }
            catch
            {
                a?.Dispose(); b?.Dispose(); listener?.Stop();
                if (client is not null) await client.DisposeAsync();
                else if (left?.IsCompletedSuccessfully == true) await left.Result.DisposeAsync();
                if (receiver is not null) await receiver.DisposeAsync();
                else if (right?.IsCompletedSuccessfully == true) await right.Result.DisposeAsync();
                aTls?.Dispose(); bTls?.Dispose(); certificate?.Dispose();
                throw;
            }
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                try { await client.DisposeAsync(); }
                finally
                {
                    if (ExpectedRecipientFailure is null)
                    {
                        var failure = await Record.ExceptionAsync(() => recipient.DisposeAsync().AsTask());
                        if (failure is not null) Assert.IsType<ChannelClosedException>(failure);
                    }
                    else
                    {
                        var failure = await Record.ExceptionAsync(() => recipient.DisposeAsync().AsTask());
                        Assert.NotNull(failure);
                        Assert.IsType(ExpectedRecipientFailure, failure);
                    }
                }
            }
            finally { a.Dispose(); b.Dispose(); listener.Stop(); certificate.Dispose(); }
        }
    }
}
