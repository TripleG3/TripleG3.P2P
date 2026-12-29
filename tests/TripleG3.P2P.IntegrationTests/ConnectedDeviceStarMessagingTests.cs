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

public sealed class ConnectedDeviceStarMessagingTests
{
    private const int PeerCount = 30;
    private const string Grant = "loopback-test-grant";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly ExperimentalPeerMessageRegistration[] Registrations =
    [
        ExperimentalPeerMessageRegistration.Create(1, (JsonTypeInfo<PeerMessage>)Json.GetTypeInfo(typeof(PeerMessage))),
        ExperimentalPeerMessageRegistration.Create(2, (JsonTypeInfo<Delivery>)Json.GetTypeInfo(typeof(Delivery)))
    ];

    [Fact]
    public async Task Thirty_authenticated_peers_exchange_broadcasts_and_skip_a_disconnected_route()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var hubCertificate = CreateCertificate("hub");
        var peers = Enumerable.Range(0, PeerCount).Select(_ => new Peer()).ToArray();
        using var hub = new ConnectedDeviceHub<string, Peer, string>(Guid.NewGuid());
        try
        {
            await Task.WhenAll(peers.Select(peer => peer.StartAsync(hubCertificate, deadline.Token)));
            foreach (var peer in peers)
                hub.Connect(peer.Connection, peer.Connection.DeviceId.ToString(), peer);
            Assert.Equal(PeerCount, hub.Snapshot.ConnectedDeviceCount);

            // Each authenticated peer sends once; the hub binds sender identity to its session, not the DTO.
            await Task.WhenAll(peers.Select(peer => peer.PeerMessaging.SendAsync(
                new PeerMessage(peer.Connection.DeviceId, $"message-{peer.Connection.DeviceId:N}"), deadline.Token)));
            foreach (var peer in peers)
            {
                var incoming = await peer.HubMessaging.ReadAsync(deadline.Token);
                Assert.Equal((ushort)1, incoming.Id);
                var message = Assert.IsType<PeerMessage>(incoming.Value);
                Assert.Equal(peer.Connection.DeviceId, message.SenderDeviceId);
                var dispatch = hub.Broadcast(peer.Connection, message);
                Assert.Equal(peer.Connection, dispatch.Sender);
                Assert.Equal(PeerCount - 1, dispatch.Recipients.Count);
                var recipients = peers.Where(recipient => recipient != peer).ToArray();
                var readers = recipients.Select(recipient => ReceiveAsync(recipient, 1, deadline.Token)).ToArray();
                var outcomes = await PublishAsync(hub, dispatch, deadline.Token);
                Assert.Equal(PeerCount - 1, outcomes.Count);
                Assert.All(outcomes, outcome => Assert.Equal(ConnectedDeviceWriteStatus.Written, outcome.Status));
                var received = await Task.WhenAll(readers);
                for (var i = 0; i < recipients.Length; i++)
                    Assert.Equal(new Delivery(peer.Connection.DeviceId, recipients[i].Connection.DeviceId, message.Text), Assert.Single(received[i]));
            }

            var sender = peers[0];
            var disconnected = peers[1];
            var second = new PeerMessage(sender.Connection.DeviceId, "after-disconnect");
            await sender.PeerMessaging.SendAsync(second, deadline.Token);
            var inbound = await sender.HubMessaging.ReadAsync(deadline.Token);
            Assert.Equal((ushort)1, inbound.Id);
            Assert.Equal(second, Assert.IsType<PeerMessage>(inbound.Value));
            var staleDispatch = hub.Broadcast(sender.Connection, second);
            hub.Disconnect(disconnected.Connection);
            await disconnected.CloseAsync().WaitAsync(deadline.Token);
            Assert.False(hub.IsConnected(disconnected.Connection));
            Assert.Equal(PeerCount - 1, hub.Snapshot.ConnectedDeviceCount);
            Assert.DoesNotContain(hub.Broadcast(sender.Connection, second).Recipients,
                route => route.DeviceId == disconnected.Connection.DeviceId);
            var remaining = peers.Skip(2).ToArray();
            var secondReaders = remaining.Select(peer => ReceiveAsync(peer, 1, deadline.Token)).ToArray();
            var attempted = new HashSet<Guid>();
            var results = await PublishAsync(hub, staleDispatch, deadline.Token, attempted);
            var stale = Assert.Single(results, result => result.DeviceId == disconnected.Connection.DeviceId);
            Assert.Equal(ConnectedDeviceWriteStatus.Stale, stale.Status);
            Assert.Equal(disconnected.Connection.ConnectionId, stale.ConnectionId);
            Assert.DoesNotContain(disconnected.Connection.DeviceId, attempted);
            Assert.Equal(PeerCount - 2, results.Count(result => result.Status == ConnectedDeviceWriteStatus.Written));
            Assert.Equal(PeerCount - 2, attempted.Count);
            var secondReceived = await Task.WhenAll(secondReaders);
            for (var i = 0; i < remaining.Length; i++)
                Assert.Equal(new Delivery(sender.Connection.DeviceId, remaining[i].Connection.DeviceId, second.Text), Assert.Single(secondReceived[i]));

            // A successful local write is not an application receipt: only the reads above establish receipt.
            // No peer, including the sender, should have an extra queued delivery.
            using var noMore = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            noMore.CancelAfter(TimeSpan.FromMilliseconds(500));
            await Task.WhenAll(peers.Where(peer => peer != disconnected).Select(async peer =>
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => peer.PeerMessaging.ReadAsync(noMore.Token).AsTask())));
            Assert.False(deadline.IsCancellationRequested);
        }
        finally
        {
            foreach (var peer in peers) peer.CloseSockets();
            await Task.WhenAll(peers.Select(peer => peer.CloseAsync())).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task<IReadOnlyList<ConnectedDeviceWriteResult>> PublishAsync(
        ConnectedDeviceHub<string, Peer, string> hub, ConnectedDeviceDispatch<PeerMessage, Peer> dispatch,
        CancellationToken token, HashSet<Guid>? attempted = null)
    {
        return await ConnectedDeviceDispatchPublisher.PublishAsync(hub, dispatch, async (route, message, cancellationToken) =>
        {
            Assert.True(hub.IsRouteCurrent(route));
            Assert.Equal(route.DeviceId, route.Route.Connection.DeviceId);
            Assert.Equal(route.ConnectionId, route.Route.Connection.ConnectionId);
            attempted?.Add(route.DeviceId);
            await route.Route.HubMessaging.SendAsync(new Delivery(dispatch.Sender.DeviceId, route.DeviceId, message.Text), cancellationToken);
        }, token);
    }

    private static async Task<Delivery[]> ReceiveAsync(Peer peer, int count, CancellationToken token)
    {
        var deliveries = new Delivery[count];
        for (var i = 0; i < count; i++)
        {
            var message = await peer.PeerMessaging.ReadAsync(token);
            Assert.Equal((ushort)2, message.Id);
            deliveries[i] = Assert.IsType<Delivery>(message.Value);
        }
        return deliveries;
    }

    private static X509Certificate2 CreateCertificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
    }

    private sealed record PeerMessage(Guid SenderDeviceId, string Text);
    private sealed record Delivery(Guid SenderDeviceId, Guid RecipientDeviceId, string Text);

    private sealed class Authorizer(Guid sessionId, string sender, string receiver) : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) =>
            ValueTask.FromResult(hello.SessionId == sessionId && hello.SenderDeviceId == sender &&
                hello.ReceiverDeviceId == receiver && hello.SessionGrant == Grant
                ? PeerTransferSessionAuthorization.Allow() : PeerTransferSessionAuthorization.Deny("unexpected identity or grant"));
    }

    private sealed class Peer
    {
        private readonly Guid deviceId = Guid.NewGuid();
        private readonly Guid sessionId = Guid.NewGuid();
        private TcpListener? listener;
        private TcpClient? client;
        private TcpClient? server;
        private SslStream? clientStream;
        private SslStream? serverStream;
        private X509Certificate2? certificate;
        private ExperimentalPeerControlSession? peerSession;
        private ExperimentalPeerControlSession? hubSession;
        private Task? closeTask;
        public DeviceConnection Connection { get; private set; }
        public ExperimentalPeerTypedMessaging PeerMessaging { get; private set; } = null!;
        public ExperimentalPeerTypedMessaging HubMessaging { get; private set; } = null!;

        public async Task StartAsync(X509Certificate2 hubCertificate, CancellationToken token)
        {
            string identity = deviceId.ToString("N");
            certificate = CreateCertificate(identity);
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            server = await listener.AcceptTcpClientAsync(token);
            listener.Stop();
            clientStream = new SslStream(client.GetStream(), false, (_, remote, _, _) => remote is not null && remote.GetRawCertData().AsSpan().SequenceEqual(hubCertificate.RawData));
            serverStream = new SslStream(server.GetStream(), false, (_, remote, _, _) => remote is not null && remote.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData));
            await Task.WhenAll(
                clientStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "hub", ClientCertificates = new X509CertificateCollection { certificate } }, token),
                serverStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = hubCertificate, ClientCertificateRequired = true }, token));
            Assert.True(clientStream.IsMutuallyAuthenticated && serverStream.IsMutuallyAuthenticated);
            PeerTransferSessionOptions Options(string local, string remote) => new(sessionId, local, remote, Grant)
            {
                Authorizer = new Authorizer(sessionId, remote, local),
                SessionInactivityTimeout = TimeSpan.FromMinutes(2)
            };
            ValueTask<bool> ValidateHub(PeerTransferSessionHello hello, ReadOnlyMemory<byte> bytes, CancellationToken _) =>
                ValueTask.FromResult(hello.SenderDeviceId == "hub" && bytes.Span.SequenceEqual(hubCertificate.RawData));
            ValueTask<bool> ValidatePeer(PeerTransferSessionHello hello, ReadOnlyMemory<byte> bytes, CancellationToken _) =>
                ValueTask.FromResult(hello.SenderDeviceId == identity && bytes.Span.SequenceEqual(certificate.RawData));
            var peerTask = ExperimentalPeerControlSession.ConnectAsync(clientStream, Options(identity, "hub"), ValidateHub, cancellationToken: token);
            var hubTask = ExperimentalPeerControlSession.AcceptAsync(serverStream, Options("hub", identity), ValidatePeer, cancellationToken: token);
            try { await Task.WhenAll(peerTask, hubTask); }
            finally
            {
                if (peerTask.IsCompletedSuccessfully) peerSession = peerTask.Result;
                if (hubTask.IsCompletedSuccessfully) hubSession = hubTask.Result;
            }
            Assert.NotNull(peerSession);
            Assert.NotNull(hubSession);
            Assert.NotEqual(Guid.Empty, hubSession.ConnectionId);
            Assert.Equal(peerSession.ConnectionId, hubSession.ConnectionId);
            Connection = new DeviceConnection(deviceId, hubSession.ConnectionId);
            PeerMessaging = new ExperimentalPeerTypedMessaging(peerSession, Registrations);
            HubMessaging = new ExperimentalPeerTypedMessaging(hubSession, Registrations);
        }

        public void CloseSockets()
        {
            listener?.Stop();
            client?.Dispose();
            server?.Dispose();
        }

        public Task CloseAsync() => closeTask ??= CloseCoreAsync();
        private async Task CloseCoreAsync()
        {
            CloseSockets();
            try
            {
                var closures = new List<Task>();
                if (peerSession is not null) closures.Add(peerSession.DisposeAsync().AsTask());
                else if (clientStream is not null) closures.Add(clientStream.DisposeAsync().AsTask());
                if (hubSession is not null) closures.Add(hubSession.DisposeAsync().AsTask());
                else if (serverStream is not null) closures.Add(serverStream.DisposeAsync().AsTask());
                await Task.WhenAll(closures);
            }
            finally { certificate?.Dispose(); }
        }
    }
}
