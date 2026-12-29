using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

public sealed class PeerTransferV2NegotiationTests
{
    [Fact]
    public async Task Mutual_tls_negotiation_confirms_epoch_and_directional_limits()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        var aAuth = new Authorizer(true);
        var bAuth = new Authorizer(true);
        var aOptions = Options(session, "a", "b", aAuth, 4, 128, 1024) with { ReceiveControlBytes = 127, CertificateAuthorizer = (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.ClientTls.RemoteCertificate!.GetRawCertData())) };
        var bOptions = Options(session, "b", "a", bAuth, 2, 64, 256) with { ReceiveControlBytes = 31, CertificateAuthorizer = (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.ServerTls.RemoteCertificate!.GetRawCertData())) };
        Task<PeerTransferV2Negotiated> a = PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, aOptions, true, deadline.Token);
        Task<PeerTransferV2Negotiated> b = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, bOptions, false, deadline.Token);
        await Task.WhenAll(a, b);
        var aResult = await a;
        var bResult = await b;
        Assert.Equal(aResult.State.Epoch, bResult.State.Epoch);
        Assert.Equal(2, aResult.RemoteCredits);
        Assert.Equal(128, bResult.RemoteFrameBytes);
        Assert.Equal(256, aResult.RemoteBudgetBytes);
        Assert.Equal(31, aResult.RemoteControlBytes);
        Assert.Equal(127, bResult.RemoteControlBytes);
        Assert.Equal("b", aAuth.Hello!.SenderDeviceId);
        Assert.Equal("a", bAuth.Hello!.SenderDeviceId);
        Assert.True(aResult.State.TryReserveLocal(out var id));
        Assert.True(bResult.State.ReceiveOpen(id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Either_authorizer_rejection_fails_both_peers(bool rejectInitiator)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        Task<PeerTransferV2Negotiated> a = PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, Options(session, "a", "b", new Authorizer(!rejectInitiator)), true, deadline.Token);
        Task<PeerTransferV2Negotiated> b = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, Options(session, "b", "a", new Authorizer(rejectInitiator)), false, deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(a, b));
        Assert.False(a.IsCompletedSuccessfully);
        Assert.False(b.IsCompletedSuccessfully);
        Assert.IsType<UnauthorizedAccessException>((rejectInitiator ? a : b).Exception!.InnerException);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Mismatched_session_or_peer_identifiers_are_rejected_before_admission(int mismatch)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        var acceptorAuthorizer = new Authorizer(true);
        var aOptions = Options(session, "a", "b", new Authorizer(true));
        var bOptions = Options(mismatch == 0 ? Guid.NewGuid() : session, mismatch == 1 ? "other" : "b", mismatch == 2 ? "other" : "a", acceptorAuthorizer);
        Task<PeerTransferV2Negotiated> a = PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, aOptions, true, deadline.Token);
        Task<PeerTransferV2Negotiated> b = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, bOptions, false, deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(a, b).WaitAsync(deadline.Token));
        Assert.IsType<InvalidDataException>((await Record.ExceptionAsync(() => b)));
        Assert.False(a.IsCompletedSuccessfully);
        Assert.False(b.IsCompletedSuccessfully);
        Assert.Null(acceptorAuthorizer.Hello);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_certificate_binding_denial_prevents_success_on_both_halves(bool denyInitiator)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        var aAuthorizer = new CertificateBindingAuthorizer(pair.ClientTls, denyInitiator ? "not-the-peer" : "b");
        var bAuthorizer = new CertificateBindingAuthorizer(pair.ServerTls, denyInitiator ? "a" : "not-the-peer");
        Task<PeerTransferV2Negotiated> a = PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, Options(session, "a", "b", aAuthorizer), true, deadline.Token);
        Task<PeerTransferV2Negotiated> b = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, Options(session, "b", "a", bAuthorizer), false, deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(a, b).WaitAsync(deadline.Token));
        Task<PeerTransferV2Negotiated> denied = denyInitiator ? a : b;
        Assert.IsType<UnauthorizedAccessException>(await Record.ExceptionAsync(() => denied));
        Assert.False(a.IsCompletedSuccessfully);
        Assert.False(b.IsCompletedSuccessfully);
        Assert.True((denyInitiator ? aAuthorizer : bAuthorizer).CheckedCertificate);
    }

    [Fact]
    public async Task Ownership_stays_with_caller_for_precondition_failures_but_transfers_before_limit_validation()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        var options = Options(Guid.NewGuid(), "a", "b", new Authorizer(true));
        await Assert.ThrowsAsync<ArgumentException>(() => PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, options with { Session = options.Session with { LocalDeviceId = "" } }, true, deadline.Token));
        Assert.True(pair.ClientTls.CanRead);
        await Assert.ThrowsAsync<ArgumentException>(() => PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, options with { Session = options.Session with { Authorizer = null } }, true, deadline.Token));
        Assert.True(pair.ClientTls.CanRead);
        await Assert.ThrowsAsync<ArgumentException>(() => PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, options, false, deadline.Token));
        Assert.True(pair.ClientTls.CanRead);
        await Assert.ThrowsAsync<InvalidDataException>(() => PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, options with { ReceiveCredits = 0 }, true, deadline.Token));
        Assert.False(pair.ClientTls.CanRead);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Certificate_evidence_callback_rejects_wrong_binding_on_either_peer(bool denyInitiator)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        byte[] expectedA = pair.ClientTls.RemoteCertificate!.GetRawCertData();
        byte[] expectedB = pair.ServerTls.RemoteCertificate!.GetRawCertData();
        bool checkedA = false, checkedB = false;
        var aOptions = Options(session, "a", "b", new Authorizer(true)) with
        { CertificateAuthorizer = (hello, certificate, _) => { checkedA = true; return ValueTask.FromResult(!denyInitiator && hello.SenderDeviceId == "b" && certificate.Span.SequenceEqual(expectedA)); } };
        var bOptions = Options(session, "b", "a", new Authorizer(true)) with
        { CertificateAuthorizer = (hello, certificate, _) => { checkedB = true; return ValueTask.FromResult(denyInitiator && hello.SenderDeviceId == "a" && certificate.Span.SequenceEqual(expectedB)); } };
        var a = PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, aOptions, true, deadline.Token);
        var b = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, bOptions, false, deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(a, b).WaitAsync(deadline.Token));
        Assert.False(a.IsCompletedSuccessfully);
        Assert.False(b.IsCompletedSuccessfully);
        Assert.IsType<UnauthorizedAccessException>(await Record.ExceptionAsync(() => denyInitiator ? a : b));
        Assert.True(denyInitiator ? checkedA : checkedB);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Negotiation_drains_uncooperative_authorization_after_cancellation(bool certificateCallback)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource cancel = new();
        var serverOptions = Options(session, "b", "a", certificateCallback ? new Authorizer(true) : new BlockingAuthorizer(entered, hostResult));
        if (certificateCallback)
            serverOptions = serverOptions with { CertificateAuthorizer = (_, _, _) => { entered.TrySetResult(true); return new ValueTask<bool>(hostResult.Task); } };
        Task<PeerTransferV2Negotiated> server = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, serverOptions, false, cancel.Token);
        Task<PeerTransferV2Negotiated> client = PeerTransferV2Negotiation.NegotiateAsync(pair.ClientTls, Options(session, "a", "b", new Authorizer(true)), true, deadline.Token);
        await entered.Task.WaitAsync(deadline.Token);
        try
        {
            cancel.Cancel();
            Assert.False(server.IsCompleted);
        }
        finally { hostResult.TrySetException(new InvalidOperationException("Late authorization failure.")); }
        Assert.IsType<InvalidOperationException>(await Record.ExceptionAsync(() => server.WaitAsync(deadline.Token)));
        Assert.NotNull(await Record.ExceptionAsync(() => client.WaitAsync(deadline.Token)));
        Assert.True(hostResult.Task.IsFaulted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Malformed_hello_fails_closed(int mode)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        Task<PeerTransferV2Negotiated> server = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, Options(session, "b", "a", new Authorizer(true)), false, deadline.Token);
        if (mode == 1)
        {
            using var buffer = new MemoryStream();
            await PeerTransferV2Wire.WriteAsync(buffer, new(PeerTransferV2FrameKind.Hello, default, new byte[] { 1 }), 8192, deadline.Token);
            byte[] bytes = buffer.ToArray();
            bytes[4] = 1;
            await pair.ClientTls.WriteAsync(bytes, deadline.Token);
        }
        else if (mode == 2)
        {
            await PeerTransferV2Wire.WriteAsync(pair.ClientTls, new(PeerTransferV2FrameKind.Hello, default, new byte[] { 1 }), 8192, deadline.Token);
        }
        Assert.NotNull(await Record.ExceptionAsync(() => server.WaitAsync(deadline.Token)));
        Assert.False(server.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Invalid_hello_fields_fail_closed(int mode)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        var auth = new Authorizer(true);
        Task<PeerTransferV2Negotiated> server = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, Options(session, "b", "a", auth), false, deadline.Token);
        byte[] payload = CreateHello(session);
        if (mode == 1) BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(16), 1);
        if (mode == 2) BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(52), 1);
        if (mode == 3) payload[^1] = 0xff;
        await PeerTransferV2Wire.WriteAsync(pair.ClientTls, new(PeerTransferV2FrameKind.Hello, default, payload), 8192, deadline.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => server.WaitAsync(deadline.Token));
        Assert.Null(auth.Hello);
    }

    [Theory]
    [InlineData(0, 4096)]
    [InlineData(2, 4096)]
    [InlineData(1, 0)]
    [InlineData(1, 4097)]
    public async Task Invalid_control_capability_and_limits_fail_closed(int capability, int limit)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        var auth = new Authorizer(true);
        Task<PeerTransferV2Negotiated> server = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, Options(session, "b", "a", auth), false, deadline.Token);
        byte[] hello = CreateHello(session);
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(60), capability);
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(64), limit);
        await PeerTransferV2Wire.WriteAsync(pair.ClientTls, new(PeerTransferV2FrameKind.Hello, default, hello), 8192, deadline.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => server.WaitAsync(deadline.Token));
        Assert.Null(auth.Hello);
    }

    [Fact]
    public async Task Handshake_rejects_non_tls_and_cancellation_disposes_owned_tls()
    {
        using var unauthenticated = new SslStream(new MemoryStream());
        await Assert.ThrowsAsync<ArgumentException>(() => PeerTransferV2Negotiation.NegotiateAsync(unauthenticated, Options(Guid.NewGuid(), "a", "b", new Authorizer(true)), true));
        Assert.True(unauthenticated.CanRead == false);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, Options(Guid.NewGuid(), "b", "a", new Authorizer(true)), false, cancelled.Token));
        Assert.False(pair.ServerTls.CanRead);
    }

    [Fact]
    public async Task Invalid_transcript_confirmation_is_rejected()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        Guid session = Guid.NewGuid();
        Task<PeerTransferV2Negotiated> server = PeerTransferV2Negotiation.NegotiateAsync(pair.ServerTls, Options(session, "b", "a", new Authorizer(true)), false, deadline.Token);
        await PeerTransferV2Wire.WriteAsync(pair.ClientTls, new(PeerTransferV2FrameKind.Hello, default, CreateHello(session)), 8192, deadline.Token);
        var response = await PeerTransferV2Wire.ReadAsync(pair.ClientTls, 8192, deadline.Token);
        Assert.Equal(PeerTransferV2FrameKind.HelloReply, response.Kind);
        await PeerTransferV2Wire.WriteAsync(pair.ClientTls, new(PeerTransferV2FrameKind.Confirm, default, new byte[32]), 8192, deadline.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => server.WaitAsync(deadline.Token));
    }

    [Fact]
    public async Task Wire_rejects_malformed_headers_before_payload_allocation()
    {
        using var buffer = new MemoryStream();
        var id = new PeerTransferV2Id(Guid.NewGuid(), PeerTransferV2Origin.Initiator, 1);
        await PeerTransferV2Wire.WriteAsync(buffer, new(PeerTransferV2FrameKind.Data, id, new byte[] { 7 }), 32, default);
        byte[] valid = buffer.ToArray();
        foreach (Action<byte[]> mutate in new Action<byte[]>[]
        {
            b => b[4] = 1, b => b[5] = 255, b => b[6] = 9, b => b[7] = 1,
            b => BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(32), int.MaxValue),
            b => BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(24), 0)
        })
        {
            byte[] bad = (byte[])valid.Clone(); mutate(bad);
            await Assert.ThrowsAsync<InvalidDataException>(async () => await PeerTransferV2Wire.ReadAsync(new MemoryStream(bad), 32, default));
        }
        var result = await PeerTransferV2Wire.ReadAsync(new MemoryStream(valid), 32, default);
        Assert.Equal(id, result.Id);
        Assert.Equal(new byte[] { 7 }, result.Payload.ToArray());
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await PeerTransferV2Wire.ReadAsync(new MemoryStream(valid[..^1]), 32, default));
    }

    [Fact]
    public async Task Credit_frame_round_trips_over_authenticated_tls_and_replay_fails()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await TlsPair.CreateAsync(deadline.Token);
        var id = new PeerTransferV2Id(Guid.NewGuid(), PeerTransferV2Origin.Initiator, 1);
        var credit = new PeerTransferV2SenderCredit(id, 1);
        using var reservation = await credit.ReserveAsync(deadline.Token);
        reservation.Commit();
        var frame = new PeerTransferV2Frame(PeerTransferV2FrameKind.Credit, id, PeerTransferV2Wire.EncodeCredit(1, 1));
        await PeerTransferV2Wire.WriteAsync(pair.ServerTls, frame, 128, deadline.Token);
        credit.ApplyCredit(await PeerTransferV2Wire.ReadAsync(pair.ClientTls, 128, deadline.Token));
        using var second = await credit.ReserveAsync(deadline.Token);
        second.Commit();
        await PeerTransferV2Wire.WriteAsync(pair.ServerTls, frame, 128, deadline.Token);
        var replay = await PeerTransferV2Wire.ReadAsync(pair.ClientTls, 128, deadline.Token);
        Assert.Throws<InvalidDataException>(() => credit.ApplyCredit(replay));
    }

    private static byte[] CreateHello(Guid session)
    {
        using MemoryStream payload = new();
        using (BinaryWriter writer = new(payload, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(session.ToByteArray()); writer.Write(2); writer.Write(Guid.NewGuid().ToByteArray());
            writer.Write(2); writer.Write(4); writer.Write(2); writer.Write(64); writer.Write((long)256);
            writer.Write((uint)1); writer.Write(4096);
            foreach (string text in new[] { "a", "b", "grant" })
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text);
                writer.Write((ushort)bytes.Length); writer.Write(bytes);
            }
        }
        return payload.ToArray();
    }

    private static PeerTransferV2NegotiationOptions Options(Guid session, string local, string remote, IPeerTransferSessionAuthorizer auth, int credits = 2, int frame = 64, long budget = 256) =>
        new(new PeerTransferSessionOptions(session, local, remote, "grant") { Authorizer = auth, HandshakeTimeout = TimeSpan.FromSeconds(5) }, 4, credits, frame, budget);

    private sealed class Authorizer(bool accept) : IPeerTransferSessionAuthorizer
    {
        internal PeerTransferSessionHello? Hello;
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken)
        {
            Hello = hello;
            return ValueTask.FromResult(accept ? PeerTransferSessionAuthorization.Allow() : PeerTransferSessionAuthorization.Deny("denied"));
        }
    }

    private sealed class BlockingAuthorizer(TaskCompletionSource<bool> entered, TaskCompletionSource<bool> result) : IPeerTransferSessionAuthorizer
    {
        public async ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken)
        {
            entered.TrySetResult(true);
            return await result.Task ? PeerTransferSessionAuthorization.Allow() : PeerTransferSessionAuthorization.Deny("Denied.");
        }
    }

    private sealed class CertificateBindingAuthorizer(SslStream stream, string expectedDevice) : IPeerTransferSessionAuthorizer
    {
        internal bool CheckedCertificate;
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken)
        {
            CheckedCertificate = stream.RemoteCertificate is not null;
            return ValueTask.FromResult(CheckedCertificate && hello.SenderDeviceId == expectedDevice
                ? PeerTransferSessionAuthorization.Allow()
                : PeerTransferSessionAuthorization.Deny("Peer certificate binding does not match."));
        }
    }

    private sealed class TlsPair : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client, server;
        private readonly X509Certificate2 certificate;
        internal SslStream ClientTls { get; }
        internal SslStream ServerTls { get; }
        private TlsPair(TcpListener listener, TcpClient client, TcpClient server, X509Certificate2 certificate, SslStream clientTls, SslStream serverTls)
        { this.listener = listener; this.client = client; this.server = server; this.certificate = certificate; ClientTls = clientTls; ServerTls = serverTls; }
        internal static async Task<TlsPair> CreateAsync(CancellationToken cancellationToken)
        {
            using RSA key = RSA.Create(2048);
            var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            TcpListener listener = new(IPAddress.Loopback, 0); listener.Start();
            TcpClient client = new();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellationToken);
            TcpClient server = await listener.AcceptTcpClientAsync(cancellationToken);
            SslStream clientTls = new(client.GetStream(), false, (_, _, _, _) => true);
            SslStream serverTls = new(server.GetStream(), false, (_, _, _, _) => true);
            await Task.WhenAll(clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate } }, cancellationToken),
                serverTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, cancellationToken));
            return new(listener, client, server, certificate, clientTls, serverTls);
        }
        public async ValueTask DisposeAsync()
        {
            await ClientTls.DisposeAsync(); await ServerTls.DisposeAsync();
            client.Dispose(); server.Dispose(); listener.Stop(); certificate.Dispose();
        }
    }
}
