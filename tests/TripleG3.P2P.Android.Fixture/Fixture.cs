using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TripleG3.P2P.Hubs;
using TripleG3.P2P.Transfer;

namespace TripleG3.P2P.AndroidFixture;

internal static class Fixture
{
    private sealed record Message(int Amount);
    private sealed record State(int Total);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly JsonTypeInfo<Message> MessageJson = (JsonTypeInfo<Message>)Json.GetTypeInfo(typeof(Message));
    private static readonly JsonTypeInfo<State> StateJson = (JsonTypeInfo<State>)Json.GetTypeInfo(typeof(State));

    internal static async Task RunAsync(string root, CancellationToken token)
    {
        Guid hub = Guid.NewGuid(), sender = Guid.NewGuid(), recipient = Guid.NewGuid(), connection = Guid.NewGuid();
        var link = new ReliablePeerLink(hub, 1, sender, recipient, connection);
        using var fence = new LocalFence();
        string path = Path.Combine(root, "recipient-" + Guid.NewGuid().ToString("N") + ".json");
        var payload = new Message(7);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, MessageJson);
        var key = new ReliableDeliveryKey(hub, 1, sender, recipient, Guid.NewGuid(), "synthetic.v1", Convert.ToHexString(SHA256.HashData(bytes)));
        await using (var store = await LocalReliablePeerRecipient<Message, State, string>.CreateNewAsync(path, fence, "synthetic.v1", MessageJson, StateJson, static (s, m) => new(s.Total + m.Amount), hub, recipient, new(0), token))
        {
            var receipt = await store.ExecuteDestinationAsync(link, key, false, async ct => await store.ApplyAsync(key, payload, ct), token);
            Require(receipt?.Key == key, "local receipt");
            Require((await store.ReadStateAsync(link, key, token)).Total == 7, "local state");
        }
        await using (var reopened = await LocalReliablePeerRecipient<Message, State, string>.OpenAsync(path, fence, "synthetic.v1", MessageJson, StateJson, static (s, m) => new(s.Total + m.Amount), token))
        {
            var receipt = await reopened.ExecuteDestinationAsync(link, key, true, ct => reopened.QueryAsync(key, ct), token);
            Require(receipt?.Key == key, "receipt reopen");
            Require((await reopened.ReadStateAsync(link, key, token)).Total == 7, "state reopen");
        }
        await RunTransportAsync(token);
        await RunTransportAsync(token);
    }

    private static async Task RunTransportAsync(CancellationToken token)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=p2p-synthetic", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        using var a = new SslStream(client.GetStream(), false, (_, remote, _, _) => remote is not null && remote.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData));
        using var b = new SslStream(server.GetStream(), false, (_, remote, _, _) => remote is not null && remote.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData));
        await Task.WhenAll(a.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "p2p-synthetic", ClientCertificates = [certificate] }, token),
            b.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, token));
        Require(a.IsMutuallyAuthenticated && b.IsMutuallyAuthenticated, "mutual TLS");
        Guid id = Guid.NewGuid();
        PeerTransferSessionOptions Options(string local, string remote) => new(id, local, remote, "synthetic") { Authorizer = new Allow() };
        ValueTask<bool> Pin(PeerTransferSessionHello _, ReadOnlyMemory<byte> der, CancellationToken ct) => ValueTask.FromResult(der.Span.SequenceEqual(certificate.RawData));
        var left = ExperimentalPeerControlSession.ConnectAsync(a, Options("left", "right"), Pin, cancellationToken: token);
        var right = ExperimentalPeerControlSession.AcceptAsync(b, Options("right", "left"), Pin, cancellationToken: token);
        await Task.WhenAll(left, right);
        await using var first = await left;
        await using var second = await right;
        var registration = ExperimentalPeerMessageRegistration.Create(1, MessageJson);
        var outbound = new ExperimentalPeerTypedMessaging(first, [registration]);
        var inbound = new ExperimentalPeerTypedMessaging(second, [registration]);
        await outbound.SendAsync(new Message(12), token);
        Require((await inbound.ReadAsync(token)).Value is Message { Amount: 12 }, "typed direct message");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await inbound.ReadAsync(cancelled.Token);
            throw new InvalidOperationException("Synthetic check failed: cancelled read succeeded");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
    }

    internal static async Task RunRemoteAsync(string host, int port, string pin, CancellationToken token)
    {
        if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetwork || port is < 1 or > 65535)
            throw new InvalidOperationException("Invalid synthetic peer endpoint.");
        byte[] expected = Convert.FromHexString(pin);
        if (expected.Length != 32) throw new InvalidOperationException("Invalid synthetic peer pin.");
        Guid? priorConnection = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=p2p-phone", key, HashAlgorithmName.SHA256);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            using var client = new TcpClient();
            await client.ConnectAsync(address, port, token);
            using var tls = new SslStream(client.GetStream(), false, (_, remote, _, _) => remote is not null &&
                CryptographicOperations.FixedTimeEquals(SHA256.HashData(remote.GetRawCertData()), expected));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "p2p-desktop", ClientCertificates = [certificate] }, token);
            Require(tls.IsMutuallyAuthenticated, "remote mutual TLS");
            var options = new PeerTransferSessionOptions(Guid.Parse("2cfd9b9b-4c14-4803-860d-72458cd16d33"), "phone", "desktop", "synthetic") { Authorizer = new Allow() };
            ValueTask<bool> Pin(PeerTransferSessionHello hello, ReadOnlyMemory<byte> der, CancellationToken ct) =>
                ValueTask.FromResult(hello.SenderDeviceId == "desktop" && CryptographicOperations.FixedTimeEquals(SHA256.HashData(der.Span), expected));
            await using var session = await ExperimentalPeerControlSession.ConnectAsync(tls, options, Pin, cancellationToken: token);
            if (priorConnection is not null) Require(session.ConnectionId != priorConnection, "fresh reconnect identity");
            priorConnection = session.ConnectionId;
            var messaging = new ExperimentalPeerTypedMessaging(session, [ExperimentalPeerMessageRegistration.Create(1, MessageJson)]);
            await messaging.SendAsync(new Message(20 + attempt), token);
            Require((await messaging.ReadAsync(token)).Value is Message answer && answer.Amount == 40 + attempt, "remote typed reply");
        }
    }

    internal static async Task RunRemoteServerAsync(string root, CancellationToken token)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=p2p-phone", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var listener = new TcpListener(IPAddress.Any, 48174);
        listener.Start();
        await File.WriteAllTextAsync(Path.Combine(root, "server-ready.txt"), Convert.ToHexString(SHA256.HashData(certificate.RawData)), token);
        Guid? previous = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            using var tls = new SslStream(client.GetStream(), false, (_, remote, _, _) => remote is not null);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, token);
            Require(tls.IsMutuallyAuthenticated && tls.RemoteCertificate is not null, "remote client TLS");
            byte[] peer = tls.RemoteCertificate!.GetRawCertData();
            var options = new PeerTransferSessionOptions(Guid.Parse("2cfd9b9b-4c14-4803-860d-72458cd16d33"), "phone", "desktop", "synthetic") { Authorizer = new Allow() };
            ValueTask<bool> Pin(PeerTransferSessionHello hello, ReadOnlyMemory<byte> der, CancellationToken ct) => ValueTask.FromResult(hello.SenderDeviceId == "desktop" && der.Span.SequenceEqual(peer));
            await using var session = await ExperimentalPeerControlSession.AcceptAsync(tls, options, Pin, cancellationToken: token);
            if (previous is not null) Require(previous != session.ConnectionId, "fresh reconnect identity");
            previous = session.ConnectionId;
            var messaging = new ExperimentalPeerTypedMessaging(session, [ExperimentalPeerMessageRegistration.Create(1, MessageJson)]);
            Require((await messaging.ReadAsync(token)).Value is Message message && message.Amount == 20 + attempt, "remote typed request");
            await messaging.SendAsync(new Message(40 + attempt), token);
        }
    }

    private static void Require(bool condition, string step)
    {
        if (!condition) throw new InvalidOperationException("Synthetic check failed: " + step);
    }

    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }
    private sealed class LocalFence : ILocalReliableDestinationFence, IDisposable
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        public async ValueTask<IAsyncDisposable> AcquireAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            return new Releaser(gate);
        }
        public void Dispose() => gate.Dispose();
        private sealed class Releaser(SemaphoreSlim gate) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; }
        }
    }
}
