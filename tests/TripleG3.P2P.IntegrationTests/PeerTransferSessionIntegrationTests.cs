using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

public sealed class PeerTransferSessionIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authenticated_tls_session_delivers_all_chunks_before_completion_without_receiver_barrier(bool concurrent)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        using var certificate = CreateCertificate();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient senderSocket = new();
        await senderSocket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using TcpClient receiverSocket = await listener.AcceptTcpClientAsync(deadline.Token);
        await using SslStream senderTls = new(senderSocket.GetStream(), false, (_, _, _, _) => true);
        await using SslStream receiverTls = new(receiverSocket.GetStream(), false, (_, _, _, _) => true);
        Task serverAuth = receiverTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        { ServerCertificate = certificate, ClientCertificateRequired = true, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, deadline.Token);
        Task clientAuth = senderTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate }, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, deadline.Token);
        await Task.WhenAll(serverAuth, clientAuth);
        Guid id = Guid.NewGuid();
        PeerTransferSessionFactory factory = new();
        var senderAuthorizer = new RecordingAuthorizer();
        var receiverAuthorizer = new RecordingAuthorizer();
        var senderOptions = CreateOptions(id, "a", "b") with { Authorizer = senderAuthorizer };
        var receiverOptions = CreateOptions(id, "b", "a") with { Authorizer = receiverAuthorizer };
        Assert.Throws<ArgumentException>(() => { _ = factory.ConnectAuthenticatedAsync(senderTls, senderOptions with { Authorizer = null }); });
        Assert.Throws<ArgumentException>(() => { _ = factory.AcceptAuthenticatedAsync(senderTls, senderOptions); });
        Task<IPeerTransferSession> accepting = factory.AcceptAuthenticatedAsync(receiverTls, receiverOptions, deadline.Token);
        Task<IPeerTransferSession> connecting = factory.ConnectAuthenticatedAsync(senderTls, senderOptions, deadline.Token);
        await Task.WhenAll(accepting, connecting);
        await using IPeerTransferSession sender = await connecting;
        await using IPeerTransferSession receiver = await accepting;
        Assert.Equal(new PeerTransferSessionHello(id, "b", "a", senderOptions.SessionGrant), Assert.Single(senderAuthorizer.Observed));
        Assert.Equal(new PeerTransferSessionHello(id, "a", "b", receiverOptions.SessionGrant), Assert.Single(receiverAuthorizer.Observed));
        var receipt = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.TransferRequested += (_, _) => ValueTask.FromResult(PeerTransferDecision.Accept());
        receiver.InboundTransferOpened += transfer => _ = ReceiveAsync(transfer);
        byte[] expected = RandomNumberGenerator.GetBytes(256 * 1024);
        IPeerTransfer outgoing = await sender.OpenTransferAsync(CreateDescriptor("ordered", expected.Length), deadline.Token);
        if (concurrent)
        {
            var writes = Enumerable.Range(0, expected.Length / 4096)
                .Select(index => outgoing.SendAsync(expected.AsMemory(index * 4096, 4096), deadline.Token)).ToArray();
            Task completion = outgoing.CompleteAsync(deadline.Token);
            await Task.WhenAll(writes);
            await completion;
        }
        else
        {
            for (int offset = 0; offset < expected.Length; offset += 4096)
                await outgoing.SendAsync(expected.AsMemory(offset, 4096), deadline.Token);
            await outgoing.CompleteAsync(deadline.Token);
        }
        byte[] actual = await receipt.Task.WaitAsync(deadline.Token);
        if (concurrent)
        {
            Assert.Equal(expected.Length, actual.Length);
            string[] expectedChunks = Enumerable.Range(0, expected.Length / 4096)
                .Select(index => Convert.ToHexString(SHA256.HashData(expected.AsSpan(index * 4096, 4096)))).Order().ToArray();
            string[] actualChunks = Enumerable.Range(0, actual.Length / 4096)
                .Select(index => Convert.ToHexString(SHA256.HashData(actual.AsSpan(index * 4096, 4096)))).Order().ToArray();
            Assert.Equal(expectedChunks, actualChunks);
        }
        else Assert.Equal(expected, actual);

        async Task ReceiveAsync(IPeerTransfer incoming)
        {
            try
            {
                using MemoryStream result = new();
                await foreach (ReadOnlyMemory<byte> chunk in incoming.ReadAllAsync(deadline.Token)) await result.WriteAsync(chunk, deadline.Token);
                await incoming.CompleteAsync(deadline.Token);
                receipt.TrySetResult(result.ToArray());
            }
            catch (Exception error) { receipt.TrySetException(error); }
        }
    }

    [Fact]
    public async Task Authenticated_session_rejects_a_mismatched_grant_before_admission()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(8));
        using var certificate = CreateCertificate();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient client = new();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using TcpClient server = await listener.AcceptTcpClientAsync(deadline.Token);
        await using SslStream outbound = new(client.GetStream(), false, (_, _, _, _) => true);
        await using SslStream inbound = new(server.GetStream(), false, (_, _, _, _) => true);
        await Task.WhenAll(inbound.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        { ServerCertificate = certificate, ClientCertificateRequired = true }, deadline.Token),
            outbound.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate } }, deadline.Token));
        Guid id = Guid.NewGuid();
        var senderOptions = CreateOptions(id, "a", "b") with { SessionGrant = "different-grant" };
        var receiverOptions = CreateOptions(id, "b", "a") with { Authorizer = new ExactGrantAuthorizer("integration-test-grant") };
        PeerTransferSessionFactory factory = new();
        Task<IPeerTransferSession> accept = factory.AcceptAuthenticatedAsync(inbound, receiverOptions, deadline.Token);
        Task<IPeerTransferSession> connect = factory.ConnectAuthenticatedAsync(outbound, senderOptions, deadline.Token);
        try
        {
            Assert.NotNull(await Record.ExceptionAsync(() => Task.WhenAll(accept, connect)));
            Assert.False(accept.IsCompletedSuccessfully);
            Assert.False(connect.IsCompletedSuccessfully);
        }
        finally
        {
            if (accept.IsCompletedSuccessfully) await (await accept).DisposeAsync();
            if (connect.IsCompletedSuccessfully) await (await connect).DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authenticated_session_denies_when_either_host_rejects(bool rejectSender)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(8));
        using var certificate = CreateCertificate();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient client = new();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using TcpClient server = await listener.AcceptTcpClientAsync(deadline.Token);
        await using SslStream outbound = new(client.GetStream(), false, (_, _, _, _) => true);
        await using SslStream inbound = new(server.GetStream(), false, (_, _, _, _) => true);
        await Task.WhenAll(inbound.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        { ServerCertificate = certificate, ClientCertificateRequired = true }, deadline.Token),
            outbound.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate } }, deadline.Token));
        Guid id = Guid.NewGuid();
        var senderOptions = CreateOptions(id, "a", "b") with { Authorizer = new DecisionAuthorizer(!rejectSender) };
        var receiverOptions = CreateOptions(id, "b", "a") with { Authorizer = new DecisionAuthorizer(rejectSender) };
        PeerTransferSessionFactory factory = new();
        Task<IPeerTransferSession> accept = factory.AcceptAuthenticatedAsync(inbound, receiverOptions, deadline.Token);
        Task<IPeerTransferSession> connect = factory.ConnectAuthenticatedAsync(outbound, senderOptions, deadline.Token);
        try
        {
            Task<IPeerTransferSession> rejected = rejectSender ? connect : accept;
            Assert.IsType<InvalidOperationException>(await Record.ExceptionAsync(() => rejected));
            Assert.NotNull(await Record.ExceptionAsync(() => rejectSender ? accept : connect));
            Assert.False(accept.IsCompletedSuccessfully);
            Assert.False(connect.IsCompletedSuccessfully);
        }
        finally
        {
            await Record.ExceptionAsync(() => Task.WhenAll(accept, connect));
            if (accept.IsCompletedSuccessfully) await (await accept).DisposeAsync();
            if (connect.IsCompletedSuccessfully) await (await connect).DisposeAsync();
        }
    }

    [Fact]
    public void Authenticated_factory_rejects_unauthenticated_stream_without_taking_ownership()
    {
        using var tls = new SslStream(new MemoryStream());
        var options = CreateOptions(Guid.NewGuid(), "a", "b");
        Assert.Throws<ArgumentException>(() => { _ = new PeerTransferSessionFactory().ConnectAuthenticatedAsync(tls, options); });
        Assert.NotNull(tls);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
    }

    [Fact]
    public async Task Session_cancels_one_transfer_without_closing_another_transfer_or_the_session()
    {
        Guid sessionId = Guid.NewGuid();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        PeerTransferSessionFactory factory = new();
        PeerTransferSessionOptions receiverOptions = CreateOptions(sessionId, "device-b", "device-a");
        Task<IPeerTransferSession> accepting = AcceptAsync(listener, factory, receiverOptions);
        await using IPeerTransferSession sender = await factory.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, port),
            CreateOptions(sessionId, "device-a", "device-b"));
        await using IPeerTransferSession receiver = await accepting;

        TaskCompletionSource<IPeerTransfer> firstInboundOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IPeerTransfer> secondInboundOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Guid> firstInboundCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentDictionary<Guid, byte[]> receivedPayloads = [];
        ConcurrentDictionary<Guid, Task> consumers = [];
        receiver.TransferRequested += (_, _) => ValueTask.FromResult(PeerTransferDecision.Accept());
        receiver.InboundTransferOpened += transfer =>
        {
            if (string.Equals(transfer.Snapshot.DisplayName, "first", StringComparison.Ordinal))
            {
                firstInboundOpened.TrySetResult(transfer);
            }
            else if (string.Equals(transfer.Snapshot.DisplayName, "second", StringComparison.Ordinal))
            {
                secondInboundOpened.TrySetResult(transfer);
            }

            consumers[transfer.Snapshot.TransferId] = ConsumeAsync(transfer, receivedPayloads, firstInboundCancelled);
        };

        IPeerTransfer first = await sender.OpenTransferAsync(CreateDescriptor("first", 8));
        await firstInboundOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await first.SendAsync(Encoding.UTF8.GetBytes("partial"));
        await first.CancelAsync("The first transfer is no longer needed.");
        await firstInboundCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        byte[] expected = Encoding.UTF8.GetBytes("The second transfer remains healthy.");
        IPeerTransfer second = await sender.OpenTransferAsync(CreateDescriptor("second", expected.Length));
        await secondInboundOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await second.SendAsync(expected);
        await second.CompleteAsync();

        Assert.True(sender.TryGetTransfer(first.Snapshot.TransferId, out PeerTransferSnapshot firstSender));
        Assert.True(receiver.TryGetTransfer(first.Snapshot.TransferId, out PeerTransferSnapshot firstReceiver));
        Assert.Equal(PeerTransferState.Cancelled, firstSender.State);
        Assert.Equal(PeerTransferState.Cancelled, firstReceiver.State);
        Assert.True(sender.TryGetTransfer(second.Snapshot.TransferId, out PeerTransferSnapshot secondSender));
        Assert.True(receiver.TryGetTransfer(second.Snapshot.TransferId, out PeerTransferSnapshot secondReceiver));
        Assert.Equal(PeerTransferState.Completed, secondSender.State);
        Assert.Equal(PeerTransferState.Completed, secondReceiver.State);
        Assert.Equal(expected, receivedPayloads[second.Snapshot.TransferId]);
        Assert.Equal(PeerTransferSessionState.Connected, sender.Snapshot.State);
        Assert.Equal(PeerTransferSessionState.Connected, receiver.Snapshot.State);

        await Task.WhenAll(consumers.Values);
    }

    private static PeerTransferSessionOptions CreateOptions(Guid sessionId, string localDeviceId, string remoteDeviceId) =>
        new(sessionId, localDeviceId, remoteDeviceId, "integration-test-grant")
        {
            Authorizer = new AllowAllAuthorizer(),
            HandshakeTimeout = TimeSpan.FromSeconds(5),
            ControlTimeout = TimeSpan.FromSeconds(5),
            HeartbeatInterval = TimeSpan.FromSeconds(30),
            SessionInactivityTimeout = TimeSpan.FromMinutes(2)
        };

    private static PeerTransferDescriptor CreateDescriptor(string displayName, long expectedLength) =>
        new(Guid.NewGuid(), PeerTransferKind.RawText, displayName, $"Transfer {displayName}", expectedLength, string.Empty);

    private static async Task<IPeerTransferSession> AcceptAsync(
        TcpListener listener,
        IPeerTransferSessionFactory factory,
        PeerTransferSessionOptions options)
    {
        TcpClient client = await listener.AcceptTcpClientAsync();
        return await factory.AcceptAsync(client, options);
    }

    private static async Task ConsumeAsync(
        IPeerTransfer transfer,
        ConcurrentDictionary<Guid, byte[]> receivedPayloads,
        TaskCompletionSource<Guid> cancelled)
    {
        using MemoryStream memory = new();
        try
        {
            await foreach (ReadOnlyMemory<byte> payload in transfer.ReadAllAsync())
            {
                await memory.WriteAsync(payload);
            }

            receivedPayloads[transfer.Snapshot.TransferId] = memory.ToArray();
            await transfer.CompleteAsync();
        }
        catch (OperationCanceledException)
        {
            cancelled.TrySetResult(transfer.Snapshot.TransferId);
        }
    }

    private sealed class ExactGrantAuthorizer(string expected) : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken) =>
            ValueTask.FromResult(hello.SessionGrant == expected ? PeerTransferSessionAuthorization.Allow() : PeerTransferSessionAuthorization.Deny("fixture grant mismatch"));
    }

    private sealed class DecisionAuthorizer(bool allow) : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken) =>
            ValueTask.FromResult(allow ? PeerTransferSessionAuthorization.Allow() : PeerTransferSessionAuthorization.Deny("fixture denied"));
    }

    private sealed class RecordingAuthorizer : IPeerTransferSessionAuthorizer
    {
        internal List<PeerTransferSessionHello> Observed { get; } = [];
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken)
        {
            Observed.Add(hello);
            return ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
        }
    }

    private sealed class AllowAllAuthorizer : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(
            PeerTransferSessionHello hello,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }
}