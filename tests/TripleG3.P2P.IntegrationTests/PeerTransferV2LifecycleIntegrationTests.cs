using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

// Integration harness only: there is intentionally no public v2 session implementation here.
public sealed class PeerTransferV2LifecycleIntegrationTests
{
    [Fact]
    public async Task Negotiated_tls_executes_120_sequential_credit_limited_transfers_and_retires_each()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var budget = new PeerTransferV2ReceiveBudget(32);
        for (int n = 0; n < 120; n++)
        {
            Assert.True(pair.A.State.TryReserveLocal(out var id));
            await pair.SendA(new(PeerTransferV2FrameKind.Open, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
            var open = await pair.ReadB(deadline.Token);
            Assert.Equal(PeerTransferV2FrameKind.Open, open.Kind);
            Assert.True(pair.B.State.ReceiveOpen(open.Id));
            using var queue = new PeerTransferV2CreditReceiveQueue(budget, 1, 32, retainBudgetUntilDispose: true);
            var senderCredit = new PeerTransferV2SenderCredit(id, 1);
            var sender = new PeerTransferV2TerminalSequence(true);
            var receiver = new PeerTransferV2TerminalSequence(false);
            for (int chunk = 0; chunk < 2; chunk++)
            {
                using var reservation = await senderCredit.ReserveAsync(deadline.Token);
                reservation.Commit();
                sender.Apply(PeerTransferV2FrameKind.Data, true);
                await pair.SendA(new(PeerTransferV2FrameKind.Data, id, new byte[] { (byte)n, (byte)chunk }), deadline.Token);
                var data = await pair.ReadB(deadline.Token);
                pair.B.State.ValidateInboundFrame(data.Id);
                Assert.Equal(PeerTransferV2FrameDisposition.Process, receiver.Apply(data.Kind, false));
                queue.Enqueue(data.Payload);
                using var buffer = (await queue.ReadAsync(deadline.Token))!;
                Assert.Equal(new byte[] { (byte)n, (byte)chunk }, buffer.Memory.ToArray());
                buffer.Dispose();
                Assert.Equal(1, queue.TakeReturnedCredits());
                receiver.Apply(PeerTransferV2FrameKind.Credit, true);
                await pair.SendB(new(PeerTransferV2FrameKind.Credit, id, PeerTransferV2Wire.EncodeCredit((ulong)chunk + 1, 1)), deadline.Token);
                var credit = await pair.ReadA(deadline.Token);
                pair.A.State.ValidateInboundFrame(credit.Id);
                sender.Apply(credit.Kind, false);
                senderCredit.ApplyCredit(credit);
            }
            sender.Apply(PeerTransferV2FrameKind.SenderCompleted, true);
            await pair.SendA(new(PeerTransferV2FrameKind.SenderCompleted, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
            receiver.Apply((await pair.ReadB(deadline.Token)).Kind, false);
            receiver.Apply(PeerTransferV2FrameKind.TransferCompleted, true);
            queue.Complete();
            pair.B.State.MarkTerminal(id);
            await pair.SendB(new(PeerTransferV2FrameKind.TransferCompleted, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
            sender.Apply((await pair.ReadA(deadline.Token)).Kind, false);
            pair.A.State.MarkTerminal(id);
            Assert.True(pair.A.State.PrepareFence(id));
            sender.Apply(PeerTransferV2FrameKind.Fence, true);
            await pair.SendA(new(PeerTransferV2FrameKind.Fence, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
            pair.A.State.FenceWritten(id);
            var fence = await pair.ReadB(deadline.Token);
            receiver.Apply(fence.Kind, false);
            pair.B.State.ReceiveFence(id);
            Assert.True(pair.B.State.PrepareAcknowledgement(id));
            receiver.Apply(PeerTransferV2FrameKind.FenceAcknowledgement, true);
            await pair.SendB(new(PeerTransferV2FrameKind.FenceAcknowledgement, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
            pair.B.State.AcknowledgementWritten(id);
            sender.Apply((await pair.ReadA(deadline.Token)).Kind, false);
            pair.A.State.ReceiveAcknowledgement(id);
            Assert.Equal(0, pair.A.State.ActiveCount);
            Assert.Equal(0, pair.B.State.ActiveCount);
        }
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task Cancellation_crossing_data_discards_with_credit_and_replayed_open_is_rejected()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        Assert.True(pair.A.State.TryReserveLocal(out var id));
        await pair.SendA(new(PeerTransferV2FrameKind.Open, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
        Assert.True(pair.B.State.ReceiveOpen((await pair.ReadB(deadline.Token)).Id));
        var budget = new PeerTransferV2ReceiveBudget(32);
        using var queue = new PeerTransferV2CreditReceiveQueue(budget, 1, 32, retainBudgetUntilDispose: true);
        var sender = new PeerTransferV2TerminalSequence(true);
        var receiver = new PeerTransferV2TerminalSequence(false);
        var credit = new PeerTransferV2SenderCredit(id, 1);
        using var reservation = await credit.ReserveAsync(deadline.Token);
        reservation.Commit();
        sender.Apply(PeerTransferV2FrameKind.Data, true);
        await pair.SendA(new(PeerTransferV2FrameKind.Data, id, new byte[] { 1 }), deadline.Token);
        receiver.Apply(PeerTransferV2FrameKind.Cancel, true);
        queue.Complete();
        pair.B.State.MarkTerminal(id);
        await pair.SendB(new(PeerTransferV2FrameKind.Cancel, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
        var data = await pair.ReadB(deadline.Token);
        Assert.Equal(PeerTransferV2FrameDisposition.DiscardData, receiver.Apply(data.Kind, false));
        queue.DiscardInFlight(data.Payload);
        sender.Apply((await pair.ReadA(deadline.Token)).Kind, false);
        pair.A.State.MarkTerminal(id);
        Assert.True(pair.A.State.PrepareFence(id));
        sender.Apply(PeerTransferV2FrameKind.Fence, true);
        await pair.SendA(new(PeerTransferV2FrameKind.Fence, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
        pair.A.State.FenceWritten(id);
        receiver.Apply((await pair.ReadB(deadline.Token)).Kind, false);
        pair.B.State.ReceiveFence(id);
        Assert.True(pair.B.State.PrepareAcknowledgement(id));
        receiver.Apply(PeerTransferV2FrameKind.FenceAcknowledgement, true);
        await pair.SendB(new(PeerTransferV2FrameKind.FenceAcknowledgement, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
        pair.B.State.AcknowledgementWritten(id);
        sender.Apply((await pair.ReadA(deadline.Token)).Kind, false);
        pair.A.State.ReceiveAcknowledgement(id);
        await pair.SendA(new(PeerTransferV2FrameKind.Open, id, ReadOnlyMemory<byte>.Empty), deadline.Token);
        var replay = await pair.ReadB(deadline.Token);
        Assert.Throws<InvalidDataException>(() => pair.B.State.ReceiveOpen(replay.Id));
    }

    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client, server;
        private readonly X509Certificate2 certificate;
        private readonly SslStream a, b;
        private readonly PeerTransferV2OutboundDispatcher aw, bw;
        internal PeerTransferV2Negotiated A { get; }
        internal PeerTransferV2Negotiated B { get; }
        private Pair(TcpListener listener, TcpClient client, TcpClient server, X509Certificate2 certificate, SslStream a, SslStream b, PeerTransferV2Negotiated aResult, PeerTransferV2Negotiated bResult)
        {
            this.listener = listener; this.client = client; this.server = server; this.certificate = certificate; this.a = a; this.b = b;
            A = aResult; B = bResult; aw = new(a, 8, 4096, 1024); bw = new(b, 8, 4096, 1024);
        }
        internal static async Task<Pair> CreateAsync(CancellationToken token)
        {
            using RSA key = RSA.Create(2048);
            var req = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 generated = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var client = new TcpClient(); await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            var server = await listener.AcceptTcpClientAsync(token);
            var a = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            var b = new SslStream(server.GetStream(), false, (_, _, _, _) => true);
            await Task.WhenAll(a.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate } }, token),
                b.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, token));
            Guid id = Guid.NewGuid();
            PeerTransferV2NegotiationOptions Opt(string local, string remote) => new(new PeerTransferSessionOptions(id, local, remote, "grant") { Authorizer = new Allow(), MaximumConcurrentTransfers = 1 }, 1, 1, 32, 32);
            var at = PeerTransferV2Negotiation.NegotiateAsync(a, Opt("a", "b"), true, token);
            var bt = PeerTransferV2Negotiation.NegotiateAsync(b, Opt("b", "a"), false, token);
            await Task.WhenAll(at, bt);
            return new(listener, client, server, certificate, a, b, await at, await bt);
        }
        internal async Task SendA(PeerTransferV2Frame frame, CancellationToken token) { Assert.True(aw.TryEnqueue(frame, out var written)); await written.WaitAsync(token); }
        internal async Task SendB(PeerTransferV2Frame frame, CancellationToken token) { Assert.True(bw.TryEnqueue(frame, out var written)); await written.WaitAsync(token); }
        internal ValueTask<PeerTransferV2Frame> ReadA(CancellationToken token) => PeerTransferV2Wire.ReadAsync(a, 1024, token);
        internal ValueTask<PeerTransferV2Frame> ReadB(CancellationToken token) => PeerTransferV2Wire.ReadAsync(b, 1024, token);
        public async ValueTask DisposeAsync()
        {
            await aw.DisposeAsync(); await bw.DisposeAsync();
            client.Dispose(); server.Dispose(); listener.Stop(); certificate.Dispose();
        }
    }
}
