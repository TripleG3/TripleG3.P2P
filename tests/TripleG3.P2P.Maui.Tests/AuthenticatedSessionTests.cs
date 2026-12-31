using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TripleG3.P2P.Maui;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.Maui.Tests;

public class AuthenticatedSessionTests
{
    [Fact]
    public async Task SupervisorReauthenticatesAndCreatesNewSessionsOnRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=maui-fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = OperatingSystem.IsWindows()
            ? X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet)
            : X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endPoint = (IPEndPoint)listener.LocalEndpoint;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientIds = new List<Guid>();
        var serverIds = new List<Guid>();
        var server = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
                using var tls = new SslStream(socket.GetStream(), false, (_, remote, _, _) =>
                    remote is not null && remote.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData));
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, timeout.Token);
                await using var session = await ExperimentalPeerControlSession.AcceptAsync(tls, Options("server", "client"), Pin, cancellationToken: timeout.Token);
                serverIds.Add(session.ConnectionId);
                Assert.Equal(new byte[] { (byte)i }, (await session.ReadAsync(timeout.Token)).ToArray());
                await session.SendAsync(new byte[] { 42 }, timeout.Token);
            }
            received.TrySetResult();
        }, timeout.Token);
        await using var supervisor = new P2PSessionSupervisor(async token =>
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync(endPoint, token);
            using var tls = new SslStream(socket.GetStream(), false, (_, remote, _, _) =>
                remote is not null && remote.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "maui-fixture", ClientCertificates = [certificate] }, token);
            await using var session = await ExperimentalPeerControlSession.ConnectAsync(tls, Options("client", "server"), Pin, cancellationToken: token);
            clientIds.Add(session.ConnectionId);
            await session.SendAsync(new byte[] { (byte)(clientIds.Count - 1) }, token);
            Assert.Equal(new byte[] { 42 }, (await session.ReadAsync(token)).ToArray());
            return clientIds.Count == 1 ? P2PSessionResult.Retry : P2PSessionResult.Complete;
        }, initialRetryDelay: TimeSpan.FromMilliseconds(10));
        await supervisor.StartAsync(timeout.Token);
        var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.StateChanged += (_, state) => { if (state.State is P2PSupervisorState.Completed or P2PSupervisorState.Failed) terminal.TrySetResult(); };
        if (supervisor.Snapshot.State is P2PSupervisorState.Completed or P2PSupervisorState.Failed) terminal.TrySetResult();
        await terminal.Task.WaitAsync(timeout.Token);
        if (server.IsFaulted) await server;
        Assert.Null(supervisor.Snapshot.Error);
        Assert.Equal(P2PSupervisorState.Completed, supervisor.Snapshot.State);
        await received.Task.WaitAsync(timeout.Token);
        await server.WaitAsync(timeout.Token);
        Assert.Equal(2, clientIds.Count);
        Assert.NotEqual(clientIds[0], clientIds[1]);
        Assert.Equal(clientIds, serverIds);

        PeerTransferSessionOptions Options(string local, string remote) => new(Guid.Parse("2cfd9b9b-4c14-4803-860d-72458cd16d33"), local, remote, "maui-test") { Authorizer = new Allow() };
        ValueTask<bool> Pin(PeerTransferSessionHello _, ReadOnlyMemory<byte> der, CancellationToken ct) => ValueTask.FromResult(der.Span.SequenceEqual(certificate.RawData));
    }

    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }
}
