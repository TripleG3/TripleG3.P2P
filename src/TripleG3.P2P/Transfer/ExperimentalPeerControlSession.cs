using System.Net.Security;

namespace TripleG3.P2P.Transfer;

/// <summary>Experimental v2 session for bounded opaque control messages. No transfer API is exposed.</summary>
/// <remarks>
/// The TLS entry points require an already authenticated, encrypted, signed, mutually authenticated, readable and writable
/// TLS stream with the correct client/server role. The trusted-channel entry points instead rely on the
/// host's explicit channel attestation; see <see cref="TrustedPeerChannel"/>. The host must validate the certificate chain
/// and bind the supplied certificate bytes to the expected peer. This type takes exclusive ownership
/// after argument and TLS precondition checks; callers must
/// not read, write, or dispose it after ownership transfers. Invalid arguments or TLS preconditions
/// leave ownership with the caller; after those checks, failure or cancellation disposes the stream.
/// V2 negotiation never falls back to v1.
/// A receive queue overflow, more than 1024 inbound controls per one-second fixed window, or a
/// protocol/transport failure ends the session. The rate limit is local and is not negotiated.
/// Disposing closes the session.
/// Host authorizers must honor cancellation and finish promptly; callbacks are drained on teardown.
/// </remarks>
public sealed class ExperimentalPeerControlSession : IAsyncDisposable
{
    private readonly PeerTransferV2SessionCore core;
    private ExperimentalPeerControlSession(PeerTransferV2SessionCore core) => this.core = core;

    /// <summary>Nonsecret connection-scoped identifier shared by both authenticated peers.</summary>
    /// <remarks>Derived from the session ID and fresh nonce contributions; a new negotiation produces
    /// a different identifier. It is not a credential, authentication proof or durable identity.</remarks>
    public Guid ConnectionId => core.ConnectionId;

    /// <summary>Negotiates an outbound session over an already mutually authenticated TLS stream.</summary>
    public static Task<ExperimentalPeerControlSession> ConnectAsync(
        SslStream stream, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        int maximumInboundControlBytes = 4096, CancellationToken cancellationToken = default) =>
        CreateAsync(stream, options, certificateAuthorizer, maximumInboundControlBytes, true, cancellationToken);

    /// <summary>Negotiates an accepted session over an already mutually authenticated TLS stream.</summary>
    public static Task<ExperimentalPeerControlSession> AcceptAsync(
        SslStream stream, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        int maximumInboundControlBytes = 4096, CancellationToken cancellationToken = default) =>
        CreateAsync(stream, options, certificateAuthorizer, maximumInboundControlBytes, false, cancellationToken);

    /// <summary>Negotiates over an explicitly host-attested connecting channel.</summary>
    public static Task<ExperimentalPeerControlSession> ConnectTrustedAsync(
        TrustedPeerChannel channel, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        int maximumInboundControlBytes = 4096, CancellationToken cancellationToken = default) =>
        CreateAsync(channel, options, certificateAuthorizer, maximumInboundControlBytes, true, cancellationToken);

    /// <summary>Negotiates over an explicitly host-attested accepting channel.</summary>
    public static Task<ExperimentalPeerControlSession> AcceptTrustedAsync(
        TrustedPeerChannel channel, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        int maximumInboundControlBytes = 4096, CancellationToken cancellationToken = default) =>
        CreateAsync(channel, options, certificateAuthorizer, maximumInboundControlBytes, false, cancellationToken);

    private static async Task<ExperimentalPeerControlSession> CreateAsync(
        object stream, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        int maximumInboundControlBytes, bool initiator, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(certificateAuthorizer);
        options.Validate();
        if (options.Authorizer is null) throw new ArgumentException("Host session authorization is required.", nameof(options));
        if (maximumInboundControlBytes is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(maximumInboundControlBytes));
        var effective = options with { MaximumConcurrentTransfers = 1 };
        var negotiatedOptions = new PeerTransferV2NegotiationOptions(effective, 1, 1, 256, 256)
        { CertificateAuthorizer = certificateAuthorizer, ReceiveControlBytes = maximumInboundControlBytes };
        var core = stream switch
        {
            SslStream tls => await PeerTransferV2SessionCore.CreateAsync(tls, negotiatedOptions, initiator, (_, _, _) => ValueTask.FromResult(false), cancellationToken).ConfigureAwait(false),
            TrustedPeerChannel channel => await PeerTransferV2SessionCore.CreateAsync(channel, negotiatedOptions, initiator, (_, _, _) => ValueTask.FromResult(false), cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException("Unsupported channel.", nameof(stream))
        };
        return new(core);
    }

    /// <summary>Sends a 1–4096-byte message, subject to the negotiated peer limit.</summary>
    /// <remarks>Cancellation is honored before admission only. Once admitted, a write cannot be retracted;
    /// success confirms local stream write, not remote receipt or processing.</remarks>
    public Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) =>
        core.SendControlAsync(message, cancellationToken);

    /// <summary>Reads one control message. Concurrent reads compete for messages.</summary>
    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken = default) =>
        (await core.ReadControlAsync(cancellationToken).ConfigureAwait(false)).Payload;

    /// <summary>Closes the owned stream and drains session work.</summary>
    public ValueTask DisposeAsync() => core.DisposeAsync();
}
