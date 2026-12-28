using System.Net;
using System.Net.Sockets;
using System.Net.Security;

namespace TripleG3.P2P.Transfer;

/// <summary>Creates outbound and accepted inbound reusable TCP peer transfer sessions.</summary>
public sealed class PeerTransferSessionFactory : IPeerTransferSessionFactory
{
    /// <summary>
    /// Creates a session over a mutually authenticated, encrypted TLS stream. The host must validate
    /// the peer certificate against the intended device and authorize the session grant on both peers.
    /// On successful validation, the session takes ownership of the stream even if the handshake fails.
    /// Legacy raw TCP APIs are unchanged and do not protect their initial handshake; use this API when
    /// the session grant must remain confidential.
    /// </summary>
    public Task<IPeerTransferSession> ConnectAuthenticatedAsync(
        SslStream stream, PeerTransferSessionOptions options, CancellationToken cancellationToken = default) =>
        CreateAuthenticatedAsync(stream, options, initiator: true, cancellationToken);

    /// <summary>Accepts a session over a host-validated mutually authenticated TLS stream.</summary>
    public Task<IPeerTransferSession> AcceptAuthenticatedAsync(
        SslStream stream, PeerTransferSessionOptions options, CancellationToken cancellationToken = default) =>
        CreateAuthenticatedAsync(stream, options, initiator: false, cancellationToken);

    private static Task<IPeerTransferSession> CreateAuthenticatedAsync(
        SslStream stream, PeerTransferSessionOptions options, bool initiator, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (!stream.IsAuthenticated || !stream.IsEncrypted || !stream.IsSigned || !stream.IsMutuallyAuthenticated ||
            !stream.CanRead || !stream.CanWrite || stream.IsServer == initiator)
            throw new ArgumentException("A connected, mutually authenticated encrypted TLS stream with the correct role is required.", nameof(stream));
        if (options.Authorizer is null)
            throw new ArgumentException("Host authorization is required for authenticated sessions.", nameof(options));
        return PeerTransferSession.CreateAsync(stream, null, options, initiator, cancellationToken);
    }

    public async Task<IPeerTransferSession> ConnectAsync(
        IPEndPoint remoteEndPoint,
        PeerTransferSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        TcpClient client = new(remoteEndPoint.AddressFamily)
        {
            NoDelay = true
        };
        try
        {
            await client.ConnectAsync(remoteEndPoint.Address, remoteEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return await PeerTransferSession.CreateAsync(client, options, initiator: true, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<IPeerTransferSession> AcceptAsync(
        TcpClient client,
        PeerTransferSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        try
        {
            return await PeerTransferSession.CreateAsync(client, options, initiator: false, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}