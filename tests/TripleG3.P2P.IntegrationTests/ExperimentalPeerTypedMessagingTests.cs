using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

public sealed class ExperimentalPeerTypedMessagingTests
{
    private sealed record Request(string Text);
    private sealed record Reply(int Number);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static ExperimentalPeerMessageRegistration Registration<T>(ushort id) where T : notnull =>
        ExperimentalPeerMessageRegistration.Create(id, (JsonTypeInfo<T>)Json.GetTypeInfo(typeof(T)));
    private static ExperimentalPeerMessageRegistration[] Registrations() => [Registration<Request>(1), Registration<Reply>(2)];

    [Fact]
    public async Task Authenticated_control_sessions_exchange_types_both_ways_without_owning_session()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var (a, b) = await pair.ControlSessionsAsync(deadline.Token);
        await using var ownedA = a;
        await using var ownedB = b;
        var left = new ExperimentalPeerTypedMessaging(a, Registrations());
        var right = new ExperimentalPeerTypedMessaging(b, Registrations());
        await Task.WhenAll(left.SendAsync(new Request("hello"), deadline.Token), right.SendAsync(new Reply(42), deadline.Token));
        var fromLeft = await right.ReadAsync(deadline.Token);
        var fromRight = await left.ReadAsync(deadline.Token);
        Assert.Equal((ushort)1, fromLeft.Id);
        Assert.Equal(new Request("hello"), Assert.IsType<Request>(fromLeft.Value));
        Assert.Equal(new Reply(42), Assert.IsType<Reply>(fromRight.Value));
        await a.SendAsync(new byte[] { 99 }, deadline.Token);
        Assert.Equal(new byte[] { 99 }, (await b.ReadAsync(deadline.Token)).ToArray());
    }

    [Fact]
    public async Task Rejects_unregistered_invalid_oversize_and_cancelled_messages()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var (a, b) = await pair.ControlSessionsAsync(deadline.Token);
        await using var ownedA = a;
        await using var ownedB = b;
        var left = new ExperimentalPeerTypedMessaging(a, Registrations());
        var right = new ExperimentalPeerTypedMessaging(b, Registrations());
        await Assert.ThrowsAsync<ArgumentException>(() => left.SendAsync("unregistered", deadline.Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => left.SendAsync(new Request(new string('x', 5000)), deadline.Token));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.SendAsync(new Request("x"), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => right.ReadAsync(cancelled.Token).AsTask());
        foreach (byte[] invalid in new byte[][] { [0, 9, 123, 125], [0, 1, 123], [0, 1, 110, 117, 108, 108], [0, 1] })
        {
            await a.SendAsync(invalid, deadline.Token);
            await Assert.ThrowsAsync<InvalidDataException>(() => right.ReadAsync(deadline.Token).AsTask());
        }
        await left.SendAsync(new Request("still usable"), deadline.Token);
        Assert.Equal(new Request("still usable"), (await right.ReadAsync(deadline.Token)).Value);
    }

    [Fact]
    public async Task Duplicate_maps_and_negotiated_smaller_limits_are_enforced()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var (a, b) = await pair.ControlSessionsAsync(deadline.Token, 32);
        await using var ownedA = a;
        await using var ownedB = b;
        Assert.Throws<ArgumentException>(() => new ExperimentalPeerTypedMessaging(a, [Registration<Request>(1), Registration<Reply>(1)]));
        Assert.Throws<ArgumentException>(() => new ExperimentalPeerTypedMessaging(a, [Registration<Request>(1), Registration<Request>(2)]));
        Assert.Throws<ArgumentException>(() => new ExperimentalPeerTypedMessaging(a, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => Registration<Request>(0));
        var left = new ExperimentalPeerTypedMessaging(a, Registrations());
        await Assert.ThrowsAsync<ArgumentException>(() => left.SendAsync(new Request(new string('x', 40)), deadline.Token));
        var right = new ExperimentalPeerTypedMessaging(b, Registrations());
        await left.SendAsync(new Request("ok"), deadline.Token);
        Assert.Equal(new Request("ok"), (await right.ReadAsync(deadline.Token)).Value);
    }

    [Fact]
    public async Task Concurrent_readers_compete_and_session_disposal_ends_a_waiting_read()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var (a, b) = await pair.ControlSessionsAsync(deadline.Token);
        await using var ownedA = a;
        await using var ownedB = b;
        var left = new ExperimentalPeerTypedMessaging(a, Registrations());
        var right = new ExperimentalPeerTypedMessaging(b, Registrations());
        var first = right.ReadAsync(deadline.Token).AsTask();
        var second = right.ReadAsync(deadline.Token).AsTask();
        await left.SendAsync(new Reply(1), deadline.Token);
        await left.SendAsync(new Reply(2), deadline.Token);
        var received = await Task.WhenAll(first, second).WaitAsync(deadline.Token);
        Assert.Equal(new[] { 1, 2 }, received.Select(x => Assert.IsType<Reply>(x.Value).Number).Order());
        var waiting = right.ReadAsync(deadline.Token).AsTask();
        await b.DisposeAsync();
        Assert.NotNull(await Record.ExceptionAsync(() => waiting.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Typed_control_channel_also_works_on_transfer_sessions()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, pair.Options("a", "b"), pair.Validate, (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, pair.Options("b", "a"), pair.Validate, (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at;
        await using var b = await bt;
        var left = new ExperimentalPeerTypedMessaging(a, Registrations());
        var right = new ExperimentalPeerTypedMessaging(b, Registrations());
        await left.SendAsync(new Reply(7), deadline.Token);
        Assert.Equal(new Reply(7), (await right.ReadAsync(deadline.Token)).Value);
    }

    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client, server;
        private readonly X509Certificate2 certificate;
        private readonly Guid id = Guid.NewGuid();
        internal SslStream A { get; }
        internal SslStream B { get; }
        private Pair(TcpListener listener, TcpClient client, TcpClient server, X509Certificate2 certificate, SslStream a, SslStream b)
        { this.listener = listener; this.client = client; this.server = server; this.certificate = certificate; A = a; B = b; }
        internal PeerTransferSessionOptions Options(string local, string remote) => new(id, local, remote, "fixture") { Authorizer = new Allow() };
        internal ValueTask<bool> Validate(PeerTransferSessionHello hello, ReadOnlyMemory<byte> remoteCertificate, CancellationToken token) => ValueTask.FromResult(remoteCertificate.Span.SequenceEqual(certificate.RawData));
        internal async Task<(ExperimentalPeerControlSession, ExperimentalPeerControlSession)> ControlSessionsAsync(CancellationToken token, int limit = 4096)
        {
            var at = ExperimentalPeerControlSession.ConnectAsync(A, Options("a", "b"), Validate, limit, token);
            var bt = ExperimentalPeerControlSession.AcceptAsync(B, Options("b", "a"), Validate, limit, token);
            await Task.WhenAll(at, bt);
            return (await at, await bt);
        }
        internal static async Task<Pair> CreateAsync(CancellationToken token)
        {
            using RSA key = RSA.Create(2048);
            var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var client = new TcpClient(); await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            var server = await listener.AcceptTcpClientAsync(token);
            var a = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            var b = new SslStream(server.GetStream(), false, (_, _, _, _) => true);
            await Task.WhenAll(a.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate } }, token), b.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, token));
            return new(listener, client, server, certificate, a, b);
        }
        public async ValueTask DisposeAsync() { await A.DisposeAsync(); await B.DisposeAsync(); client.Dispose(); server.Dispose(); listener.Stop(); certificate.Dispose(); }
    }
}
