using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TripleG3.P2P.Transfer;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var request = new CertificateRequest("CN=p2p-desktop", key, HashAlgorithmName.SHA256);
using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
using var listener = new TcpListener(IPAddress.Any, 0);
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

sealed record Message(int Amount);
sealed class Allow : IPeerTransferSessionAuthorizer
{
    public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
}
