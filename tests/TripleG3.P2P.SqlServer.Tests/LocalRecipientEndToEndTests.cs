using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Data.SqlClient;
using TripleG3.P2P.Hubs;
using TripleG3.P2P.SqlServer;
using TripleG3.P2P.Transfer;
using Xunit;

// Single-process loopback fixture: the local fence is synthetic, not a distributed authority.
public sealed class LocalRecipientEndToEndTests : IAsyncLifetime
{
    private const string Master = "Server=(localdb)\\MSSQLLocalDB;Database=master;Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private const string Contract = "local-e2e.v1";
    private const string DatabasePrefix = "P2P_LocalE2E_";
    private readonly string database = DatabasePrefix + Guid.NewGuid().ToString("N");
    private readonly string directory = Path.Combine(AppContext.BaseDirectory, "LocalRecipientEndToEnd", Guid.NewGuid().ToString("N"));
    private bool createAttempted;
    private bool ownsDirectory;
    private string DataFile => Path.Combine(directory, "ledger.mdf");
    private string LogFile => Path.Combine(directory, "ledger.ldf");
    private string ConnectionString => $"Server=(localdb)\\MSSQLLocalDB;Database={database};Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private sealed record Message(int Amount);
    private sealed record State(int Total);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly JsonTypeInfo<Message> MessageJson = (JsonTypeInfo<Message>)JsonOptions.GetTypeInfo(typeof(Message));
    private static readonly JsonTypeInfo<State> StateJson = (JsonTypeInfo<State>)JsonOptions.GetTypeInfo(typeof(State));
    private static State Add(State state, Message message) => new(state.Total + message.Amount);

    public LocalRecipientEndToEndTests() { }
    private LocalRecipientEndToEndTests(string existingDatabase) => database = existingDatabase;

    public Task InitializeAsync() => InitializeAsync(failAfterCreate: false);

    private async Task InitializeAsync(bool failAfterCreate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            if (Directory.Exists(directory)) throw new IOException("Fixture directory already exists.");
            Directory.CreateDirectory(directory);
            ownsDirectory = true;
            await using var connection = new SqlConnection(Master);
            await connection.OpenAsync(deadline.Token);
            await using (var check = new SqlCommand("SELECT DB_ID(@name)", connection) { CommandTimeout = 10 })
            {
                check.Parameters.AddWithValue("@name", database);
                if (await check.ExecuteScalarAsync(deadline.Token) is not DBNull)
                    throw new InvalidOperationException("Fixture database name is already in use.");
            }
            static string Literal(string value) => value.Replace("'", "''");
            await using (var command = new SqlCommand($"CREATE DATABASE [{database}] ON PRIMARY (NAME=N'{database}', FILENAME=N'{Literal(DataFile)}') LOG ON (NAME=N'{database}_log', FILENAME=N'{Literal(LogFile)}')", connection) { CommandTimeout = 30 })
            {
                createAttempted = true;
                await command.ExecuteNonQueryAsync(deadline.Token);
                if (failAfterCreate) throw new IOException("Synthetic uncertain CREATE result.");
            }
            await ApplySchema("LeaseSchema.sql", deadline.Token);
            await ApplySchema("DeliverySchema.sql", deadline.Token);
        }
        catch (Exception original)
        {
            try { await DisposeAsync(); }
            catch (Exception cleanup) { throw new AggregateException("Fixture setup and targeted cleanup failed.", original, cleanup); }
            throw;
        }
    }

    public Task DisposeAsync() => DisposeAsync(DataFile, LogFile);

    private async Task DisposeAsync(string expectedDataFile, string expectedLogFile)
    {
        if (createAttempted)
        {
            if (!database.StartsWith(DatabasePrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(database[DatabasePrefix.Length..], "N", out _))
                throw new InvalidOperationException("Refusing to clean up an unexpected database name.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using var connection = new SqlConnection(Master);
            await connection.OpenAsync(deadline.Token);
            // An uncertain CREATE is safe to drop only if both database files are the ones reserved by this fixture.
            string sql = $"""
                IF DB_ID(@name) IS NOT NULL
                BEGIN
                    IF (SELECT COUNT(*) FROM sys.master_files WHERE database_id=DB_ID(@name)) <> 2
                       OR NOT EXISTS (SELECT 1 FROM sys.master_files WHERE database_id=DB_ID(@name) AND type=0 AND physical_name=@data)
                       OR NOT EXISTS (SELECT 1 FROM sys.master_files WHERE database_id=DB_ID(@name) AND type=1 AND physical_name=@log)
                        THROW 51000, 'Refusing to drop a database with unexpected files.', 1;
                    ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{database}];
                END
                """;
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
            command.Parameters.AddWithValue("@name", database);
            command.Parameters.AddWithValue("@data", expectedDataFile);
            command.Parameters.AddWithValue("@log", expectedLogFile);
            await command.ExecuteNonQueryAsync(deadline.Token);
            createAttempted = false;
        }
        if (ownsDirectory && Directory.Exists(directory)) Directory.Delete(directory, true);
        ownsDirectory = false;
    }

    private async Task ApplySchema(string file, CancellationToken token)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file), token);
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        foreach (var batch in sql.Replace("\r\n", "\n").Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries))
        {
            await using var command = new SqlCommand(batch, connection) { CommandTimeout = 10 };
            await command.ExecuteNonQueryAsync(token);
        }
    }

    [Fact]
    public async Task UncertainCreateCleansOnlyOwnedDatabase()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var fixture = new LocalRecipientEndToEndTests();
        try
        {
            await Assert.ThrowsAsync<IOException>(() => fixture.InitializeAsync(failAfterCreate: true));
            await using var connection = new SqlConnection(Master);
            await connection.OpenAsync(deadline.Token);
            await using var command = new SqlCommand("SELECT DB_ID(@name)", connection) { CommandTimeout = 10 };
            command.Parameters.AddWithValue("@name", fixture.database);
            Assert.Equal(DBNull.Value, await command.ExecuteScalarAsync(deadline.Token));
            Assert.False(Directory.Exists(fixture.directory));
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Fact]
    public async Task ExistingDatabaseIsNeverDroppedOnCreateFailure()
    {
        var fixture = new LocalRecipientEndToEndTests(database);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.InitializeAsync());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using var connection = new SqlConnection(Master);
            await connection.OpenAsync(deadline.Token);
            await using var command = new SqlCommand("SELECT DB_ID(@name)", connection) { CommandTimeout = 10 };
            command.Parameters.AddWithValue("@name", database);
            Assert.NotEqual(DBNull.Value, await command.ExecuteScalarAsync(deadline.Token));
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Fact]
    public async Task UncertainCleanupRefusesDatabaseWithDifferentFiles()
    {
        var fixture = new LocalRecipientEndToEndTests();
        try
        {
            await fixture.InitializeAsync();
            await Assert.ThrowsAsync<SqlException>(() => fixture.DisposeAsync(
                Path.Combine(fixture.directory, "unexpected.mdf"), fixture.LogFile));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using var connection = new SqlConnection(Master);
            await connection.OpenAsync(deadline.Token);
            await using var command = new SqlCommand("SELECT DB_ID(@name)", connection) { CommandTimeout = 10 };
            command.Parameters.AddWithValue("@name", fixture.database);
            Assert.NotEqual(DBNull.Value, await command.ExecuteScalarAsync(deadline.Token));
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Fact]
    public void PeerEvidenceCheckerRejectsJsonBase64EncodedCredentialText()
    {
        var synthetic = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { payload = Encoding.UTF8.GetBytes(synthetic) });
        Assert.Throws<Xunit.Sdk.FalseException>(() => AssertPeerDidNotReceive(bytes, "synthetic-connection", "synthetic-database", synthetic));
    }

    [Fact]
    public async Task LocalFileRecipientDeliversAndReconcilesLostResponseAcrossEpoch()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        using var hub = new ConnectedDeviceHub<string, string, string>(Guid.NewGuid());
        var host = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        var recipient = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        var offline = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(host, "host", "host"); hub.Connect(recipient, "recipient", "recipient"); hub.Connect(offline, "offline", "offline");
        var authority = new SqlServerHostAuthority(ConnectionString, TimeSpan.FromSeconds(120), 10);
        var lease = (await authority.TryAcquireAsync(hub.Snapshot.HubId, host.DeviceId, ct))!;
        Assert.NotNull(lease);
        var ledger = new SqlServerReliableConnectedDeviceLedger(authority, (_, _, _, _, token) => { token.ThrowIfCancellationRequested(); return Task.CompletedTask; }, 10);
        var link = new ReliablePeerLink(hub.Snapshot.HubId, lease.Host.Epoch, host.DeviceId, recipient.DeviceId, recipient.ConnectionId);
        using var localFence = new LocalFence(link);
        var path = Path.Combine(directory, "recipient.json");
        ReliableDeliveryKey lost, offlineKey;
        await using (var store = await LocalReliablePeerRecipient<Message, State, string>.CreateNewAsync(path, localFence, Contract, MessageJson, StateJson, Add, link.HubId, link.RecipientDeviceId, new(0), ct))
        {
            await using var pair = await Pair.CreateAsync(link, lease, store, ct);
            var delivery = new ReliableConnectedDeviceDelivery<string, string, string>(hub, lease, ledger, pair.Client);
            var delivered = await delivery.CreateToAsync(host, recipient.DeviceId, Guid.NewGuid(), Contract, new Message(4), MessageJson, ct);
            Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await delivery.AttemptAsync(host, delivered, false, ct));
            Assert.Equal(new State(4), await store.ReadStateAsync(link, delivered, ct));
            Assert.Equal(new ReliableDeliveryReceipt(delivered), await store.ExecuteDestinationAsync(link, delivered, true, token => store.QueryAsync(delivered, token), ct));
            Assert.Equal(new ReliableDeliveryReceipt(delivered), (await ledger.LookupAsync(lease, delivered.DeliveryId, recipient.DeviceId, ct)).Receipt);

            var keys = await delivery.CreateBroadcastAsync(host, Guid.NewGuid(), Contract, new Message(7), MessageJson, ct);
            lost = Assert.Single(keys, key => key.RecipientDeviceId == recipient.DeviceId);
            offlineKey = Assert.Single(keys, key => key.RecipientDeviceId == offline.DeviceId);
            hub.Disconnect(offline);
            Assert.Equal(ReliableDeliveryAttempt.Stale, await delivery.AttemptAsync(host, offlineKey, false, ct));
            pair.Fence.DropAfterCommit = true;
            pair.ExpectedRecipientFailure = typeof(IOException);
            Assert.Equal(ReliableDeliveryAttempt.Uncertain, await delivery.AttemptAsync(host, lost, false, ct));
            Assert.Equal(new State(11), await store.ReadStateAsync(link, lost, ct));
            Assert.Equal(new ReliableDeliveryReceipt(lost), await store.ExecuteDestinationAsync(link, lost, true, token => store.QueryAsync(lost, token), ct));
            Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await ledger.LookupAsync(lease, lost.DeliveryId, recipient.DeviceId, ct)).Status);
            Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await ledger.LookupAsync(lease, offlineKey.DeliveryId, offline.DeviceId, ct)).Status);
            pair.AssertPeerDidNotReceive(ConnectionString, database, lease.Credential);
        }
        Assert.True(File.Exists(path));
        await authority.ReleaseAsync(lease, ct);
        var nextHost = new DeviceConnection(Guid.NewGuid(), Guid.NewGuid());
        hub.Connect(nextHost, "next-host", "next-host");
        hub.Disconnect(recipient);
        recipient = new DeviceConnection(recipient.DeviceId, Guid.NewGuid());
        hub.Connect(recipient, "recipient", "reconnected");
        var nextLease = (await authority.TryAcquireAsync(hub.Snapshot.HubId, nextHost.DeviceId, ct))!;
        Assert.NotNull(nextLease);
        Assert.True(nextLease.Host.Epoch > lease.Host.Epoch);
        var nextLink = new ReliablePeerLink(link.HubId, nextLease.Host.Epoch, nextHost.DeviceId, recipient.DeviceId, recipient.ConnectionId);
        await localFence.ReplaceAsync(nextLink, ct);
        await using (var reopened = await LocalReliablePeerRecipient<Message, State, string>.OpenAsync(path, localFence, Contract, MessageJson, StateJson, Add, ct))
        await using (var pair = await Pair.CreateAsync(nextLink, nextLease, reopened, ct))
        {
            var route = hub.RouteTo(nextHost, recipient.DeviceId, lost.DeliveryId).Recipients.Single();
            Assert.Equal(new ReliableDeliveryReceipt(lost), await pair.Client.QueryReceiptAsync(nextLease, route, lost, ct));
            Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await ledger.LookupAsync(nextLease, lost.DeliveryId, recipient.DeviceId, ct)).Status);
            var recovered = new ReliableConnectedDeviceDelivery<string, string, string>(hub, nextLease, ledger, pair.Client);
            Assert.Equal(ReliableDeliveryAttempt.Stale, await recovered.AttemptAsync(nextHost, lost, false, ct));
            Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await recovered.AttemptAsync(nextHost, lost, true, ct));
            Assert.Equal(ReliableDeliveryAttempt.Acknowledged, await recovered.AttemptAsync(nextHost, lost, true, ct));
            var acknowledged = await ledger.LookupAsync(nextLease, lost.DeliveryId, recipient.DeviceId, ct);
            Assert.Equal(ReliableDeliveryLookupStatus.Acknowledged, acknowledged.Status);
            Assert.Equal(new ReliableDeliveryReceipt(lost), acknowledged.Receipt);
            Assert.Equal(ReliableDeliveryLookupStatus.Pending, (await ledger.LookupAsync(nextLease, offlineKey.DeliveryId, offline.DeviceId, ct)).Status);
            Assert.Equal(new State(11), await reopened.ReadStateAsync(nextLink, lost, ct));
            pair.AssertPeerDidNotReceive(ConnectionString, database, lease.Credential, nextLease.Credential);
        }
    }

    // The fixture serializes replacement with all admitted destination operations and checks the complete link.
    private sealed class LocalFence(ReliablePeerLink current) : ILocalReliableDestinationFence, IDisposable
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        public async ValueTask<IAsyncDisposable> AcquireAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly, CancellationToken token)
        {
            await gate.WaitAsync(token);
            if (link != current || key.HubId != current.HubId || key.RecipientDeviceId != current.RecipientDeviceId || key.OriginEpoch > current.Epoch || (key.OriginEpoch == current.Epoch && key.SenderDeviceId != current.HostDeviceId) || (!queryOnly && key.OriginEpoch != current.Epoch))
            { gate.Release(); throw new InvalidOperationException("Unauthorized synthetic link."); }
            return new Lease(gate);
        }
        public async Task ReplaceAsync(ReliablePeerLink next, CancellationToken token)
        { await gate.WaitAsync(token); try { current = next; } finally { gate.Release(); } }
        public void Dispose() => gate.Dispose();
        private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
        { public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; } }
    }

    private sealed class WireFence(ReliablePeerLink expected, ConnectedDeviceHostLease expectedLease, LocalReliablePeerRecipient<Message, State, string> store) : IReliablePeerFence<string>
    {
        public bool DropAfterCommit;
        public Task ExecuteSendAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<string> route, Func<CancellationToken, Task> send, CancellationToken token)
        {
            if (lease != expectedLease || route.HubId != expected.HubId || route.DeviceId != expected.RecipientDeviceId || route.ConnectionId != expected.RouteConnectionId)
                throw new InvalidOperationException("Unexpected synthetic sender authority.");
            return send(token);
        }
        public async Task<ReliableDeliveryReceipt?> ExecuteDestinationAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly, Func<CancellationToken, Task<ReliableDeliveryReceipt?>> operation, CancellationToken token)
        {
            var receipt = await store.ExecuteDestinationAsync(link, key, queryOnly, operation, token);
            if (DropAfterCommit && !queryOnly) throw new IOException("Synthetic lost response after commit.");
            return receipt;
        }
    }

    private sealed class Allow : IPeerTransferSessionAuthorizer
    { public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow()); }

    // Captures actual decrypted bytes read by the peer, not merely a DTO or a redacted log.
    private sealed class CaptureStream(Stream inner) : Stream
    {
        private readonly MemoryStream captured = new();
        public byte[] Snapshot() { lock (captured) return captured.ToArray(); }
        private void Capture(ReadOnlySpan<byte> data) { lock (captured) captured.Write(data); }
        public override int Read(byte[] buffer, int offset, int count) { int n = inner.Read(buffer, offset, count); Capture(buffer.AsSpan(offset, n)); return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) { int n = await inner.ReadAsync(buffer, token); Capture(buffer.Span[..n]); return n; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => inner.WriteAsync(buffer, token);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => inner.WriteAsync(buffer, offset, count, token);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { inner.Dispose(); captured.Dispose(); } base.Dispose(disposing); }
        public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); captured.Dispose(); GC.SuppressFinalize(this); }
    }

    private static void AssertPeerDidNotReceive(byte[] bytes, string connectionString, string databaseName, params string[] credentials)
    {
        Assert.NotEmpty(bytes);
        foreach (var value in credentials.Prepend(databaseName).Prepend(connectionString))
        {
            Assert.False(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)) >= 0, "Peer received a sender value in UTF-8.");
            Assert.False(bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(value)) >= 0, "Peer received a sender value in UTF-16LE.");
            var escaped = JsonSerializer.Serialize(value).Trim('"');
            Assert.False(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(escaped)) >= 0, "Peer received a JSON-escaped sender value.");
        }
        foreach (var credential in credentials)
        {
            var raw = Convert.FromBase64String(credential);
            Assert.Equal(32, raw.Length);
            Assert.False(bytes.AsSpan().IndexOf(raw) >= 0, "Peer received raw bearer bytes.");
            var encodedText = Convert.ToBase64String(Encoding.UTF8.GetBytes(credential));
            Assert.False(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(encodedText)) >= 0, "Peer received Base64-encoded bearer text.");
        }
    }

    private sealed class Pair(TcpListener listener, TcpClient a, TcpClient b, X509Certificate2 certificate, CaptureStream capture, ReliablePeerControlTransport<string> client, ReliablePeerControlRecipient<Message, string> recipient, WireFence fence) : IAsyncDisposable
    {
        public ReliablePeerControlTransport<string> Client => client;
        public WireFence Fence => fence;
        public Type? ExpectedRecipientFailure { get; set; }
        public void AssertPeerDidNotReceive(string connectionString, string databaseName, params string[] credentials) =>
            LocalRecipientEndToEndTests.AssertPeerDidNotReceive(capture.Snapshot(), connectionString, databaseName, credentials);
        public static async Task<Pair> CreateAsync(ReliablePeerLink link, ConnectedDeviceHostLease lease, LocalReliablePeerRecipient<Message, State, string> store, CancellationToken token)
        {
            X509Certificate2? certificate = null; TcpListener? listener = null; TcpClient? a = null, b = null;
            SslStream? aTls = null, bTls = null; CaptureStream? capture = null;
            Task<ExperimentalPeerControlSession>? left = null, right = null;
            ReliablePeerControlRecipient<Message, string>? receiver = null; ReliablePeerControlTransport<string>? client = null;
            try
            {
                using RSA key = RSA.Create(2048);
                var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
                certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
                listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
                a = new TcpClient(); await a.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token); b = await listener.AcceptTcpClientAsync(token);
                aTls = new SslStream(a.GetStream(), false, (_, cert, _, _) => cert is not null && cert.GetRawCertData().SequenceEqual(certificate.RawData));
                bTls = new SslStream(b.GetStream(), false, (_, cert, _, _) => cert is not null && cert.GetRawCertData().SequenceEqual(certificate.RawData));
                await Task.WhenAll(aTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate } }, token), bTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, token));
                Assert.True(aTls.IsMutuallyAuthenticated); Assert.True(bTls.IsMutuallyAuthenticated);
                capture = new CaptureStream(bTls);
                var id = Guid.NewGuid();
                PeerTransferSessionOptions Options(string local, string remote) => new(id, local, remote, "fixture") { Authorizer = new Allow() };
                ValueTask<bool> Validate(PeerTransferSessionHello hello, ReadOnlyMemory<byte> cert, CancellationToken ct) => ValueTask.FromResult(cert.Span.SequenceEqual(certificate.RawData));
                left = ExperimentalPeerControlSession.ConnectAsync(aTls, Options("host", "recipient"), Validate, maximumInboundControlBytes: 4096, cancellationToken: token);
                // Attest the already mutually authenticated TLS channel so the peer's plaintext reads can be inspected.
                var channel = new TrustedPeerChannel(capture, bTls.RemoteCertificate!.GetRawCertData(), initiator: false);
                right = ExperimentalPeerControlSession.AcceptTrustedAsync(channel, Options("recipient", "host"), Validate, maximumInboundControlBytes: 4096, cancellationToken: token);
                await Task.WhenAll(left, right);
                var fence = new WireFence(link, lease, store);
                receiver = new ReliablePeerControlRecipient<Message, string>(await right, link, fence, store, store, Contract, MessageJson, TimeSpan.FromSeconds(5));
                client = new ReliablePeerControlTransport<string>(await left, link, fence, TimeSpan.FromSeconds(5));
                return new(listener, a, b, certificate, capture, client, receiver, fence);
            }
            catch
            {
                a?.Dispose(); b?.Dispose(); listener?.Stop();
                if (client is not null) await client.DisposeAsync(); else if (left?.IsCompletedSuccessfully == true) await left.Result.DisposeAsync();
                if (receiver is not null) await receiver.DisposeAsync(); else if (right?.IsCompletedSuccessfully == true) await right.Result.DisposeAsync();
                capture?.Dispose(); aTls?.Dispose(); bTls?.Dispose(); certificate?.Dispose(); throw;
            }
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                try { await client.DisposeAsync(); }
                finally
                {
                    var failure = await Record.ExceptionAsync(() => recipient.DisposeAsync().AsTask());
                    if (ExpectedRecipientFailure is not null) { Assert.NotNull(failure); Assert.IsType(ExpectedRecipientFailure, failure); }
                    else if (failure is not null) Assert.IsType<ChannelClosedException>(failure);
                }
            }
            finally { a.Dispose(); b.Dispose(); listener.Stop(); certificate.Dispose(); }
        }
    }
}
