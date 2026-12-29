using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

public sealed class PeerTransferV2SessionCoreTests
{
    [Fact]
    public async Task Automated_sessions_complete_120_transfers_with_bounded_credit()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        for (int i = 0; i < 120; i++)
        {
            var outgoing = await pair.A.OpenAsync(deadline.Token);
            var incoming = await pair.B.AcceptAsync(deadline.Token);
            await outgoing.SendAsync(new byte[] { (byte)i }, deadline.Token);
            using var first = (await incoming.ReadAsync(deadline.Token))!;
            Assert.Equal((byte)i, first.Memory.Span[0]);
            Task second = outgoing.SendAsync(new byte[] { 42 }, deadline.Token);
            Assert.False(second.IsCompleted);
            first.Dispose(); incoming.ReturnCredit();
            await second.WaitAsync(deadline.Token);
            using var last = (await incoming.ReadAsync(deadline.Token))!;
            Assert.Equal((byte)42, last.Memory.Span[0]);
            last.Dispose();
            outgoing.SenderComplete();
            await incoming.WaitSenderDoneAsync(deadline.Token);
            incoming.Complete();
            Assert.Equal(PeerTransferV2TerminalOutcome.Completed, await outgoing.WaitRetiredAsync(deadline.Token));
            Assert.Equal(PeerTransferV2TerminalOutcome.Completed, await incoming.WaitRetiredAsync(deadline.Token));
        }
    }

    [Fact]
    public async Task Cancellation_retires_and_session_remains_usable()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(deadline.Token);
        var incoming = await pair.B.AcceptAsync(deadline.Token);
        await outgoing.SendAsync(new byte[] { 1 }, deadline.Token);
        outgoing.Cancel();
        Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await outgoing.WaitRetiredAsync(deadline.Token));
        Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await incoming.WaitRetiredAsync(deadline.Token));
        var next = await pair.A.OpenAsync(deadline.Token);
        var nextIn = await pair.B.AcceptAsync(deadline.Token);
        next.Cancel();
        await next.WaitRetiredAsync(deadline.Token);
        await nextIn.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Cancel_before_accept_does_not_leave_a_stale_notification()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var cancelled = await pair.A.OpenAsync(deadline.Token);
        cancelled.Cancel();
        await cancelled.WaitRetiredAsync(deadline.Token);
        var next = await pair.A.OpenAsync(deadline.Token);
        var accepted = await pair.B.AcceptAsync(deadline.Token);
        Assert.Equal(next.Id, accepted.Id);
        next.Cancel();
        await next.WaitRetiredAsync(deadline.Token);
        await accepted.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Simultaneous_opens_leave_no_stranded_open_waiters()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        using var start = new ManualResetEventSlim(false);
        Task<PeerTransferV2SessionCore.Transfer> first = Task.Run(async () => { start.Wait(deadline.Token); return await pair.A.OpenAsync(deadline.Token); });
        Task<PeerTransferV2SessionCore.Transfer> second = Task.Run(async () => { start.Wait(deadline.Token); return await pair.B.OpenAsync(deadline.Token); });
        start.Set();
        await Record.ExceptionAsync(() => Task.WhenAll(first, second).WaitAsync(deadline.Token));
        Assert.True(first.IsCompleted);
        Assert.True(second.IsCompleted);
        if (first.IsCompletedSuccessfully)
        {
            var accepted = await pair.B.AcceptAsync(deadline.Token);
            (await first).Cancel();
            await (await first).WaitRetiredAsync(deadline.Token);
            await accepted.WaitRetiredAsync(deadline.Token);
        }
        if (second.IsCompletedSuccessfully)
        {
            var accepted = await pair.A.AcceptAsync(deadline.Token);
            (await second).Cancel();
            await (await second).WaitRetiredAsync(deadline.Token);
            await accepted.WaitRetiredAsync(deadline.Token);
        }
    }

    [Fact]
    public async Task Hostile_data_for_unknown_transfer_closes_session_and_wakes_accept()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        Task<PeerTransferV2SessionCore.Transfer> pending = pair.B.AcceptAsync(deadline.Token).AsTask();
        var unknown = new PeerTransferV2Id(Guid.NewGuid(), PeerTransferV2Origin.Initiator, 1);
        await pair.SendRawAAsync(new(PeerTransferV2FrameKind.Data, unknown, new byte[] { 1 }), deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => pending.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Credit_exhaustion_fails_closed_without_waiting_for_consumer()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(deadline.Token);
        var incoming = await pair.B.AcceptAsync(deadline.Token);
        await outgoing.SendAsync(new byte[] { 1 }, deadline.Token);
        await pair.SendRawAAsync(new(PeerTransferV2FrameKind.Data, outgoing.Id, new byte[] { 2 }), deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => incoming.WaitRetiredAsync(deadline.Token)));
        Assert.NotNull(await Record.ExceptionAsync(() => outgoing.WaitRetiredAsync(deadline.Token)));
    }

    [Fact]
    public async Task Oversized_data_is_rejected_even_below_wire_control_limit()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(deadline.Token);
        var incoming = await pair.B.AcceptAsync(deadline.Token);
        await pair.SendRawAAsync(new(PeerTransferV2FrameKind.Data, outgoing.Id, new byte[33]), deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => incoming.WaitRetiredAsync(deadline.Token)));
        Assert.NotNull(await Record.ExceptionAsync(() => outgoing.WaitRetiredAsync(deadline.Token)));
    }

    [Fact]
    public async Task Receiver_cancellation_wakes_blocked_sender_and_retires()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(deadline.Token);
        var incoming = await pair.B.AcceptAsync(deadline.Token);
        await outgoing.SendAsync(new byte[] { 1 }, deadline.Token);
        Task blocked = outgoing.SendAsync(new byte[] { 2 }, deadline.Token);
        Assert.False(blocked.IsCompleted);
        incoming.Cancel();
        Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await outgoing.WaitRetiredAsync(deadline.Token));
        Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await incoming.WaitRetiredAsync(deadline.Token));
        Assert.NotNull(await Record.ExceptionAsync(() => blocked.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Teardown_wakes_sender_waiting_for_credit()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(deadline.Token);
        await pair.B.AcceptAsync(deadline.Token);
        await outgoing.SendAsync(new byte[] { 1 }, deadline.Token);
        Task blocked = outgoing.SendAsync(new byte[] { 2 }, deadline.Token);
        Assert.False(blocked.IsCompleted);
        await pair.B.DisposeAsync();
        Assert.NotNull(await Record.ExceptionAsync(() => blocked.WaitAsync(deadline.Token)));
    }

    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client, server;
        private readonly X509Certificate2 cert;
        private readonly SslStream aStream;
        internal PeerTransferV2SessionCore A { get; }
        internal PeerTransferV2SessionCore B { get; }
        private Pair(TcpListener listener, TcpClient client, TcpClient server, X509Certificate2 cert, SslStream aStream, PeerTransferV2SessionCore a, PeerTransferV2SessionCore b)
        { this.listener = listener; this.client = client; this.server = server; this.cert = cert; this.aStream = aStream; A = a; B = b; }
        internal static async Task<Pair> CreateAsync(CancellationToken token)
        {
            using RSA key = RSA.Create(2048);
            var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var client = new TcpClient(); await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            var server = await listener.AcceptTcpClientAsync(token);
            var a = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            var b = new SslStream(server.GetStream(), false, (_, _, _, _) => true);
            await Task.WhenAll(a.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { cert } }, token), b.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert, ClientCertificateRequired = true }, token));
            Guid id = Guid.NewGuid();
            PeerTransferV2NegotiationOptions Options(string local, string remote) => new(new PeerTransferSessionOptions(id, local, remote, "grant") { Authorizer = new Allow(), MaximumConcurrentTransfers = 1 }, 1, 1, 32, 32);
            var at = PeerTransferV2SessionCore.CreateAsync(a, Options("a", "b"), true, token);
            var bt = PeerTransferV2SessionCore.CreateAsync(b, Options("b", "a"), false, token);
            await Task.WhenAll(at, bt);
            return new(listener, client, server, cert, a, await at, await bt);
        }
        internal async Task SendRawAAsync(PeerTransferV2Frame frame, CancellationToken token) =>
            await PeerTransferV2Wire.WriteAsync(aStream, frame, 8192, token);
        public async ValueTask DisposeAsync() { await A.DisposeAsync(); await B.DisposeAsync(); client.Dispose(); server.Dispose(); listener.Stop(); cert.Dispose(); }
    }
}
