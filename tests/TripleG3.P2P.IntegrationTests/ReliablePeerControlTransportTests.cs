using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TripleG3.P2P.Hubs;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

public sealed class ReliablePeerControlTransportTests
{
    private sealed record Payload(string Value);
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly JsonTypeInfo<Payload> Json = (JsonTypeInfo<Payload>)Options.GetTypeInfo(typeof(Payload));

    [Fact]
    public async Task Mutual_tls_send_and_query_correlate_durable_receipts_without_reapplying()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var missing = pair.Envelope("missing");
        Assert.Null(await pair.Client.QueryReceiptAsync(pair.Lease, pair.Route, missing.Key, deadline.Token));
        Assert.Equal(0, pair.Store.Applies);
        var delivery = pair.Envelope("one");
        Assert.Equal(delivery.Key, (await pair.Client.SendAsync(pair.Lease, pair.Route, delivery, deadline.Token))?.Key);
        Assert.Equal(delivery.Key, (await pair.Client.QueryReceiptAsync(pair.Lease, pair.Route, delivery.Key, deadline.Token))?.Key);
        Assert.Equal(1, pair.Store.Applies);
        var concurrent = Enumerable.Range(0, 8).Select(_ => pair.Client.QueryReceiptAsync(pair.Lease, pair.Route, delivery.Key, deadline.Token));
        Assert.All(await Task.WhenAll(concurrent), receipt => Assert.Equal(delivery.Key, receipt?.Key));
        Assert.Equal(1, pair.Store.Applies);
    }

    [Fact]
    public async Task Rejected_stale_route_and_corrupt_receipt_fail_closed()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var delivery = pair.Envelope("test");
        var wrongRoute = pair.Route with { ConnectionId = Guid.NewGuid() };
        await Assert.ThrowsAsync<InvalidDataException>(() => pair.Client.SendAsync(pair.Lease, wrongRoute, delivery, deadline.Token));
        var oldKey = delivery.Key with { OriginEpoch = 2 };
        await Assert.ThrowsAsync<InvalidDataException>(() => pair.Client.SendAsync(pair.Lease, pair.Route, delivery with { Key = oldKey }, deadline.Token));
        pair.Fence.RejectDestination = true;
        var failed = pair.Client.SendAsync(pair.Lease, pair.Route, delivery, deadline.Token);
        await Assert.ThrowsAnyAsync<Exception>(() => failed);
        Assert.Equal(0, pair.Store.Applies);
        await Assert.ThrowsAnyAsync<Exception>(() => pair.Client.QueryReceiptAsync(pair.Lease, pair.Route, delivery.Key, deadline.Token));
    }

    [Fact]
    public async Task Lost_receipt_is_reconciled_on_new_authenticated_link_without_reapply()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var store = new Store();
        var link = NewLink();
        ReliableDeliveryEnvelope delivery;
        await using (var first = await Pair.CreateAsync(deadline.Token, store, link))
        {
            delivery = first.Envelope("persisted");
            first.Fence.DropAfterCommit = true;
            await Assert.ThrowsAnyAsync<Exception>(() => first.Client.SendAsync(first.Lease, first.Route, delivery, deadline.Token));
            Assert.Equal(1, store.Applies);
        }
        var next = link with { Epoch = link.Epoch + 1, HostDeviceId = Guid.NewGuid(), RouteConnectionId = Guid.NewGuid() };
        await using var reconnected = await Pair.CreateAsync(deadline.Token, store, next);
        Assert.Equal(delivery.Key, (await reconnected.Client.QueryReceiptAsync(reconnected.Lease, reconnected.Route, delivery.Key, deadline.Token))?.Key);
        Assert.Equal(1, store.Applies);
    }

    [Fact]
    public async Task Maximum_payload_survives_wire_encoding_and_invalid_digest_is_rejected()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var envelope = pair.Envelope(new string('x', 2036));
        Assert.Equal(2048, envelope.Payload.Length);
        Assert.Equal(envelope.Key, (await pair.Client.SendAsync(pair.Lease, pair.Route, envelope, deadline.Token))?.Key);
        var corrupted = envelope.Payload.ToArray(); corrupted[0] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => pair.Client.SendAsync(pair.Lease, pair.Route, envelope with { Payload = corrupted }, deadline.Token));
    }

    [Fact]
    public async Task Negotiated_smaller_wire_limit_rejects_before_application_and_fences_client()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token, limit: 256);
        var delivery = pair.Envelope(new string('x', 400));
        await Assert.ThrowsAnyAsync<Exception>(() => pair.Client.SendAsync(pair.Lease, pair.Route, delivery, deadline.Token));
        Assert.Equal(0, pair.Store.Applies);
        await Assert.ThrowsAnyAsync<Exception>(() => pair.Client.SendAsync(pair.Lease, pair.Route, delivery, deadline.Token));
    }

    [Fact]
    public async Task Cancelled_fence_token_never_sends_and_callback_is_closed_after_drain()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        pair.Fence.CancelSendToken = true;
        var delivery = pair.Envelope("must not arrive");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pair.Client.SendAsync(pair.Lease, pair.Route, delivery, deadline.Token));
        await pair.Client.DisposeAsync();
        await Record.ExceptionAsync(() => pair.Recipient.Completion.WaitAsync(deadline.Token));
        Assert.True(pair.Recipient.Completion.IsCompleted);
        Assert.Equal(0, pair.Store.Applies);
        Assert.Equal(0, pair.Fence.DestinationCalls);
        Assert.NotNull(pair.Fence.SavedSend);
        Assert.Throws<InvalidOperationException>((Action)(() => { _ = pair.Fence.SavedSend!(CancellationToken.None); }));
        Assert.Equal(0, pair.Store.Applies);
    }

    [Fact]
    public async Task Destination_callback_is_closed_after_successful_request()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        await pair.Client.SendAsync(pair.Lease, pair.Route, pair.Envelope("once"), deadline.Token);
        Assert.NotNull(pair.Fence.SavedOperation);
        Assert.Throws<InvalidOperationException>((Action)(() => { _ = pair.Fence.SavedOperation!(CancellationToken.None); }));
        Assert.Equal(1, pair.Store.Applies);
    }

    [Fact]
    public async Task Timeout_fences_link_and_disposal_waits_for_stuck_host_callback()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        pair.Fence.HoldSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pair.Client.QueryReceiptAsync(pair.Lease, pair.Route, pair.Envelope("wait").Key, deadline.Token));
        await Assert.ThrowsAsync<TimeoutException>(() => pair.Client.DisposeAsync().AsTask());
        pair.Fence.HoldSend.SetResult();
        await pair.Client.DisposeAsync();
    }

    [Fact]
    public async Task Destination_shutdown_does_not_abandon_noncooperative_application()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        pair.Store.HoldApply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var send = pair.Client.SendAsync(pair.Lease, pair.Route, pair.Envelope("blocked"), deadline.Token);
        await pair.Store.Entered.Task.WaitAsync(deadline.Token);
        await Assert.ThrowsAsync<TimeoutException>(() => pair.Recipient.DisposeAsync().AsTask());
        pair.Store.HoldApply.SetResult();
        await Assert.ThrowsAnyAsync<Exception>(() => send);
        await pair.Recipient.DisposeAsync();
    }

    [Fact]
    public async Task Destination_rejects_fabricated_and_mismatched_receipts()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        pair.Store.WrongReceipt = true;
        await Assert.ThrowsAnyAsync<Exception>(() => pair.Client.SendAsync(pair.Lease, pair.Route, pair.Envelope("bad"), deadline.Token));
    }

    private static ReliablePeerLink NewLink() => new(Guid.NewGuid(), 3, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    private sealed class Store : IReliableConnectedDeviceReceiver<Payload>, IReliablePeerReceiptLookup
    {
        private readonly Dictionary<ReliableDeliveryKey, ReliableDeliveryReceipt> receipts = new();
        public int Applies;
        public bool WrongReceipt;
        public TaskCompletionSource? HoldApply;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ReliableDeliveryReceipt> ApplyAsync(ReliableDeliveryKey key, Payload value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Entered.TrySetResult();
            if (HoldApply is not null) await HoldApply.Task;
            Applies++;
            var receipt = new ReliableDeliveryReceipt(WrongReceipt ? key with { DeliveryId = Guid.NewGuid() } : key);
            receipts[key] = receipt;
            return receipt;
        }
        public Task<ReliableDeliveryReceipt?> QueryAsync(ReliableDeliveryKey key, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(receipts.GetValueOrDefault(key));
        }
    }

    // Fixture only: no cross-process authority or durable storage is claimed.
    private sealed class Fence : IReliablePeerFence<string>
    {
        public bool RejectDestination, DropAfterCommit, CancelSendToken;
        public int DestinationCalls;
        public Func<CancellationToken, Task>? SavedSend;
        public Func<CancellationToken, Task<ReliableDeliveryReceipt?>>? SavedOperation;
        public TaskCompletionSource? HoldSend;
        public async Task ExecuteSendAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<string> route, Func<CancellationToken, Task> send, CancellationToken token)
        {
            SavedSend = send;
            if (HoldSend is not null) await HoldSend.Task;
            if (CancelSendToken)
            {
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                await send(cancelled.Token);
            }
            else await send(token);
        }
        public async Task<ReliableDeliveryReceipt?> ExecuteDestinationAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly, Func<CancellationToken, Task<ReliableDeliveryReceipt?>> operation, CancellationToken token)
        {
            Interlocked.Increment(ref DestinationCalls);
            SavedOperation = operation;
            if (RejectDestination) throw new InvalidOperationException("Rejected by authority.");
            var receipt = await operation(token);
            if (DropAfterCommit) throw new IOException("Lost response after commit.");
            return receipt;
        }
    }

    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient socketA, socketB;
        private readonly X509Certificate2 certificate;
        private readonly ReliablePeerControlRecipient<Payload, string> recipient;
        public ReliablePeerControlTransport<string> Client { get; }
        public ReliablePeerControlRecipient<Payload, string> Recipient => recipient;
        public ConnectedDeviceHostLease Lease { get; }
        public ConnectedDeviceRoute<string> Route { get; }
        public Store Store { get; }
        public Fence Fence { get; }
        private readonly ReliablePeerLink link;
        private Pair(TcpListener listener, TcpClient socketA, TcpClient socketB, X509Certificate2 certificate,
            ReliablePeerControlTransport<string> client, ReliablePeerControlRecipient<Payload, string> recipient, ReliablePeerLink link, Store store, Fence fence)
        {
            this.listener = listener; this.socketA = socketA; this.socketB = socketB; this.certificate = certificate;
            Client = client; this.recipient = recipient; this.link = link; Store = store; Fence = fence;
            Lease = new(new(link.HubId, link.HostDeviceId, link.Epoch), "private-host-credential", CancellationToken.None);
            Route = new(link.HubId, link.RecipientDeviceId, link.RouteConnectionId, 1, "route", CancellationToken.None);
        }
        public ReliableDeliveryEnvelope Envelope(string text)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(text), Json);
            return new(new(link.HubId, link.Epoch, link.HostDeviceId, link.RecipientDeviceId, Guid.NewGuid(), "fixture", Convert.ToHexString(SHA256.HashData(payload))), payload);
        }
        public static async Task<Pair> CreateAsync(CancellationToken token, Store? store = null, ReliablePeerLink? link = null, int limit = 4096)
        {
            link ??= NewLink(); store ??= new();
            using RSA key = RSA.Create(2048);
            var req = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var generated = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var a = new TcpClient(); await a.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            var b = await listener.AcceptTcpClientAsync(token);
            var aTls = new SslStream(a.GetStream(), false, (_, cert, _, _) => cert is not null && cert.GetRawCertData().SequenceEqual(certificate.RawData));
            var bTls = new SslStream(b.GetStream(), false, (_, cert, _, _) => cert is not null && cert.GetRawCertData().SequenceEqual(certificate.RawData));
            await Task.WhenAll(aTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate } }, token),
                bTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, token));
            var id = Guid.NewGuid();
            PeerTransferSessionOptions SessionOptions(string local, string remote) => new(id, local, remote, "fixture") { Authorizer = new Allow() };
            ValueTask<bool> Validate(PeerTransferSessionHello hello, ReadOnlyMemory<byte> cert, CancellationToken ct) => ValueTask.FromResult(cert.Span.SequenceEqual(certificate.RawData));
            var left = ExperimentalPeerControlSession.ConnectAsync(aTls, SessionOptions("host", "recipient"), Validate, maximumInboundControlBytes: limit, cancellationToken: token);
            var right = ExperimentalPeerControlSession.AcceptAsync(bTls, SessionOptions("recipient", "host"), Validate, maximumInboundControlBytes: limit, cancellationToken: token);
            await Task.WhenAll(left, right);
            var fence = new Fence();
            var recipient = new ReliablePeerControlRecipient<Payload, string>(await right, link, fence, store, store, "fixture", Json, TimeSpan.FromSeconds(2));
            var client = new ReliablePeerControlTransport<string>(await left, link, fence, TimeSpan.FromSeconds(2));
            return new(listener, a, b, certificate, client, recipient, link, store, fence);
        }
        public async ValueTask DisposeAsync()
        {
            try { await Client.DisposeAsync(); } catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException) { }
            try { await recipient.DisposeAsync(); } catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException) { }
            socketA.Dispose(); socketB.Dispose(); listener.Stop(); certificate.Dispose();
        }
    }
}
