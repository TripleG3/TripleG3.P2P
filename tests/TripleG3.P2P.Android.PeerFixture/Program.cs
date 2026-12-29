using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TripleG3.P2P.Transfer;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
if (args.Length == 3)
{
    await ClientAsync(args[0], int.Parse(args[1]), args[2], timeout.Token);
    return;
}
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var request = new CertificateRequest("CN=p2p-desktop", key, HashAlgorithmName.SHA256);
using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
using var listener = new TcpListener(IPAddress.Any, 48173);
listener.Start();
Console.WriteLine($"READY {((IPEndPoint)listener.LocalEndpoint).Port} {Convert.ToHexString(SHA256.HashData(certificate.RawData))}");
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
var registration = ExperimentalPeerMessageRegistration.Create(1, (JsonTypeInfo<Message>)json.GetTypeInfo(typeof(Message)));
Guid? previous = null;
for (int iteration = 0; iteration < 2; iteration++)
{
    using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
    using var tls = new SslStream(socket.GetStream(), false, (_, remote, _, _) => remote is not null);
    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, timeout.Token);
    if (!tls.IsMutuallyAuthenticated || tls.RemoteCertificate is null) throw new InvalidOperationException("Synthetic client TLS failed.");
    byte[] peer = tls.RemoteCertificate.GetRawCertData();
    var options = new PeerTransferSessionOptions(Guid.Parse("2cfd9b9b-4c14-4803-860d-72458cd16d33"), "desktop", "phone", "synthetic") { Authorizer = new Allow() };
    ValueTask<bool> Pin(PeerTransferSessionHello hello, ReadOnlyMemory<byte> der, CancellationToken ct) => ValueTask.FromResult(hello.SenderDeviceId == "phone" && der.Span.SequenceEqual(peer));
    await using var session = await ExperimentalPeerControlSession.AcceptAsync(tls, options, Pin, cancellationToken: timeout.Token);
    if (previous == session.ConnectionId) throw new InvalidOperationException("Reconnect did not create a new session.");
    previous = session.ConnectionId;
    var messages = new ExperimentalPeerTypedMessaging(session, [registration]);
    if ((await messages.ReadAsync(timeout.Token)).Value is not Message message || message.Amount != 20 + iteration)
        throw new InvalidDataException("Unexpected synthetic peer message.");
    await messages.SendAsync(new Message(40 + iteration), timeout.Token);
}
Console.WriteLine("PEER PASS");

static async Task ClientAsync(string host, int port, string pin, CancellationToken token)
{
    var expected = Convert.FromHexString(pin);
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    var registration = ExperimentalPeerMessageRegistration.Create(1, (JsonTypeInfo<Message>)json.GetTypeInfo(typeof(Message)));
    Guid? previous = null;
    for (int iteration = 0; iteration < 2; iteration++)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=p2p-desktop", key, HashAlgorithmName.SHA256);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Parse(host), port, token);
        using var tls = new SslStream(socket.GetStream(), false, (_, remote, _, _) => remote is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(remote.GetRawCertData()), expected));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "p2p-phone", ClientCertificates = [certificate] }, token);
        if (!tls.IsMutuallyAuthenticated) throw new InvalidOperationException("Synthetic mutual TLS failed.");
        var options = new PeerTransferSessionOptions(Guid.Parse("2cfd9b9b-4c14-4803-860d-72458cd16d33"), "desktop", "phone", "synthetic") { Authorizer = new Allow() };
        ValueTask<bool> Pin(PeerTransferSessionHello hello, ReadOnlyMemory<byte> der, CancellationToken ct) => ValueTask.FromResult(hello.SenderDeviceId == "phone" && CryptographicOperations.FixedTimeEquals(SHA256.HashData(der.Span), expected));
        await using var session = await ExperimentalPeerControlSession.ConnectAsync(tls, options, Pin, cancellationToken: token);
        if (previous == session.ConnectionId) throw new InvalidOperationException("Reconnect did not create a new session.");
        previous = session.ConnectionId;
        var messages = new ExperimentalPeerTypedMessaging(session, [registration]);
        await messages.SendAsync(new Message(20 + iteration), token);
        if ((await messages.ReadAsync(token)).Value is not Message response || response.Amount != 40 + iteration)
            throw new InvalidDataException("Unexpected synthetic response.");
    }
    Console.WriteLine("PEER PASS");
}

sealed record Message(int Amount);
sealed class Allow : IPeerTransferSessionAuthorizer
{
    public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
}
