using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

public sealed class ExperimentalPeerControlSessionTests
{
    [Fact]
    public async Task Public_sessions_exchange_bounded_messages_and_dispose_owned_streams()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var optionsA = Options(pair.Id, "a", "b");
        var optionsB = Options(pair.Id, "b", "a");
        ValueTask<bool> Validate(PeerTransferSessionHello hello, ReadOnlyMemory<byte> certificate, CancellationToken _) =>
            ValueTask.FromResult(certificate.Span.SequenceEqual(pair.Certificate.RawData));
        var aTask = ExperimentalPeerControlSession.ConnectAsync(pair.A, optionsA, Validate, 16, deadline.Token);
        var bTask = ExperimentalPeerControlSession.AcceptAsync(pair.B, optionsB, Validate, 8, deadline.Token);
        await Task.WhenAll(aTask, bTask);
        await using var a = await aTask;
        await using var b = await bTask;
        Assert.NotEqual(Guid.Empty, a.ConnectionId);
        Assert.Equal(a.ConnectionId, b.ConnectionId);
        using CancellationTokenSource cancelled = new(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a.SendAsync(new byte[] { 1 }, cancelled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => a.SendAsync(new byte[9], deadline.Token));
        await a.SendAsync(new byte[] { 3, 4 }, deadline.Token);
        Assert.Equal(new byte[] { 3, 4 }, (await b.ReadAsync(deadline.Token)).ToArray());
        await b.SendAsync(new byte[12], deadline.Token);
        Assert.Equal(12, (await a.ReadAsync(deadline.Token)).Length);
        Task<ReadOnlyMemory<byte>> cancelledRead = b.ReadAsync(cancelled.Token).AsTask();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledRead);
        Task<ReadOnlyMemory<byte>> waiting = b.ReadAsync(deadline.Token).AsTask();
        await a.DisposeAsync();
        Assert.NotNull(await Record.ExceptionAsync(() => waiting.WaitAsync(deadline.Token)));
        Assert.False(pair.A.CanRead);
    }

    [Fact]
    public async Task Reconnection_with_same_session_identity_has_fresh_shared_connection_id()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        Guid sessionId = Guid.NewGuid();
        Guid? previous = null;
        for (int i = 0; i < 2; i++)
        {
            await using var pair = await Pair.CreateAsync(deadline.Token);
            ValueTask<bool> Validate(PeerTransferSessionHello _, ReadOnlyMemory<byte> certificate, CancellationToken token) =>
                ValueTask.FromResult(certificate.Span.SequenceEqual(pair.Certificate.RawData));
            var aTask = ExperimentalPeerControlSession.ConnectAsync(pair.A, Options(sessionId, "a", "b"), Validate, cancellationToken: deadline.Token);
            var bTask = ExperimentalPeerControlSession.AcceptAsync(pair.B, Options(sessionId, "b", "a"), Validate, cancellationToken: deadline.Token);
            await Task.WhenAll(aTask, bTask);
            await using var a = await aTask;
            await using var b = await bTask;
            Assert.NotEqual(Guid.Empty, a.ConnectionId);
            Assert.Equal(a.ConnectionId, b.ConnectionId);
            if (previous.HasValue) Assert.NotEqual(previous.Value, a.ConnectionId);
            previous = a.ConnectionId;
        }
    }

    [Fact]
    public async Task Concurrent_bidirectional_control_producers_preserve_all_messages()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var aTask = ExperimentalPeerControlSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        var bTask = ExperimentalPeerControlSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        await Task.WhenAll(aTask, bTask);
        await using var a = await aTask;
        await using var b = await bTask;
        for (int batch = 0; batch < 20; batch++)
        {
            Task[] writes = Enumerable.Range(0, 4).Select(i => a.SendAsync(new byte[] { (byte)i }, deadline.Token))
                .Concat(Enumerable.Range(0, 4).Select(i => b.SendAsync(new byte[] { (byte)(i + 10) }, deadline.Token))).ToArray();
            await Task.WhenAll(writes).WaitAsync(deadline.Token);
            var readA = new HashSet<byte>(); var readB = new HashSet<byte>();
            for (int i = 0; i < 4; i++)
            {
                readA.Add((await a.ReadAsync(deadline.Token)).Span[0]);
                readB.Add((await b.ReadAsync(deadline.Token)).Span[0]);
            }
            Assert.Equal(new byte[] { 10, 11, 12, 13 }, readA.Order());
            Assert.Equal(new byte[] { 0, 1, 2, 3 }, readB.Order());
        }
    }

    [Fact]
    public async Task Wrong_certificate_authorization_fails_both_sides()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var a = ExperimentalPeerControlSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(false), cancellationToken: deadline.Token);
        var b = ExperimentalPeerControlSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(a, b).WaitAsync(deadline.Token));
        Assert.IsType<UnauthorizedAccessException>(await Record.ExceptionAsync(() => a));
        Assert.False(b.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Public_client_rejects_v1_frame_without_fallback()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var connecting = ExperimentalPeerControlSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        var hello = await PeerTransferV2Wire.ReadAsync(pair.B, 8192, deadline.Token);
        Assert.Equal(PeerTransferV2FrameKind.Hello, hello.Kind);
        using MemoryStream buffer = new();
        await PeerTransferV2Wire.WriteAsync(buffer, new(PeerTransferV2FrameKind.HelloReply, default, hello.Payload), 8192, deadline.Token);
        byte[] frame = buffer.ToArray(); frame[4] = 1;
        await pair.B.WriteAsync(frame, deadline.Token);
        Assert.IsType<InvalidDataException>(await Record.ExceptionAsync(() => connecting.WaitAsync(deadline.Token)));
        Assert.False(pair.A.CanRead);
    }

    [Fact]
    public async Task Invalid_tls_precondition_leaves_stream_with_caller()
    {
        using MemoryStream underlying = new();
        using SslStream tls = new(underlying, leaveInnerStreamOpen: true);
        await Assert.ThrowsAsync<ArgumentException>(() => ExperimentalPeerControlSession.ConnectAsync(tls, Options(Guid.NewGuid(), "a", "b"), (_, _, _) => ValueTask.FromResult(true)));
        Assert.True(underlying.CanRead);
    }

    private static PeerTransferSessionOptions Options(Guid id, string local, string remote) =>
        new(id, local, remote, "fixture") { Authorizer = new Allow() };
    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client, server;
        internal X509Certificate2 Certificate { get; }
        internal SslStream A { get; }
        internal SslStream B { get; }
        internal Guid Id { get; } = Guid.NewGuid();
        private Pair(TcpListener listener, TcpClient client, TcpClient server, X509Certificate2 certificate, SslStream a, SslStream b)
        { this.listener = listener; this.client = client; this.server = server; Certificate = certificate; A = a; B = b; }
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
        public async ValueTask DisposeAsync() { await A.DisposeAsync(); await B.DisposeAsync(); client.Dispose(); server.Dispose(); listener.Stop(); Certificate.Dispose(); }
    }
}
