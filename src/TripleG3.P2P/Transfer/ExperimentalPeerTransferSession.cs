using System.Buffers.Binary;
using System.Net.Security;

namespace TripleG3.P2P.Transfer;

/// <summary>Explicit experimental v2 binary transfers over mutually authenticated TLS or a host-attested channel.</summary>
/// <remarks>
/// Both peers must use this API; it does not fall back to v1. The host validates certificate chains,
/// binds the certificate to the expected device, authorizes the session, and approves every inbound
/// transfer. Callbacks must honor cancellation promptly and must not start detached work; teardown
/// drains them. Up to two transfers may be active per session. Control-only and older transfer sessions reject negotiation.
/// Trusted channels require the host to provide a verified protected connection and its actual peer certificate;
/// see <see cref="TrustedPeerChannel"/>. Argument and channel precondition failures leave stream ownership with the caller; after those checks
/// the session owns the stream, including negotiation failures. Dispose the session asynchronously.
/// </remarks>
public sealed class ExperimentalPeerTransferSession : IAsyncDisposable
{
    /// <summary>Default transfer limit, retained for callers that do not opt in.</summary>
    public const int MaximumTransferBytes = 512 * 1024;
    /// <summary>Largest configurable transfer limit; data is still streamed using bounded credits.</summary>
    public const int HardMaximumTransferBytes = 2 * 1024 * 1024;
    public const int MaximumMetadataBytes = 4088;
    private const int FrameBytes = 16384;
    private const int Credits = 4;
    private readonly PeerTransferV2SessionCore core;
    private ExperimentalPeerTransferSession(PeerTransferV2SessionCore core, int localLimit)
    {
        this.core = core;
        MaximumNegotiatedTransferBytes = Math.Min(localLimit, core.RemoteTransferBytes ?? throw new InvalidDataException("Missing transfer limit."));
    }

    /// <summary>Nonsecret identifier shared by peers for this connection, not a durable identity.</summary>
    public Guid ConnectionId => core.ConnectionId;
    /// <summary>Maximum size of an outgoing data frame negotiated with the peer.</summary>
    public int MaximumSendChunkBytes => core.RemoteFrameBytes;
    /// <summary>Maximum transfer length in either direction, the minimum of the two advertised limits.</summary>
    public int MaximumNegotiatedTransferBytes { get; }

    /// <summary>Negotiates a transfer session on the TLS client side.</summary>
    /// <param name="stream">Authenticated, mutually authenticated, encrypted and signed client TLS stream.</param>
    /// <param name="options">Session identity and mandatory host session authorizer.</param>
    /// <param name="certificateAuthorizer">Binds the actual remote certificate to the intended peer.</param>
    /// <param name="approveInbound">Approves each inbound opaque metadata and declared byte length.</param>
    /// <param name="cancellationToken">Cancels negotiation.</param>
    public static Task<ExperimentalPeerTransferSession> ConnectAsync(SslStream stream, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        Func<ReadOnlyMemory<byte>, int, CancellationToken, ValueTask<bool>> approveInbound, CancellationToken cancellationToken = default) =>
        CreateAsync(stream, options, certificateAuthorizer, approveInbound, MaximumTransferBytes, true, cancellationToken);

    /// <summary>Negotiates a client session with an explicit maximum inbound transfer length from 1 through 2 MiB.</summary>
    /// <remarks>Both directions enforce the smaller of the peers' advertised limits.</remarks>
    public static Task<ExperimentalPeerTransferSession> ConnectAsync(SslStream stream, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        Func<ReadOnlyMemory<byte>, int, CancellationToken, ValueTask<bool>> approveInbound, int maximumInboundTransferBytes, CancellationToken cancellationToken = default) =>
        CreateAsync(stream, options, certificateAuthorizer, approveInbound, maximumInboundTransferBytes, true, cancellationToken);

    /// <summary>Negotiates a transfer session on the TLS server side, with the same authorization requirements as ConnectAsync.</summary>
    public static Task<ExperimentalPeerTransferSession> AcceptAsync(SslStream stream, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        Func<ReadOnlyMemory<byte>, int, CancellationToken, ValueTask<bool>> approveInbound, CancellationToken cancellationToken = default) =>
        CreateAsync(stream, options, certificateAuthorizer, approveInbound, MaximumTransferBytes, false, cancellationToken);

    /// <summary>Negotiates a server session with an explicit maximum inbound transfer length from 1 through 2 MiB.</summary>
    /// <remarks>Both directions enforce the smaller of the peers' advertised limits.</remarks>
    public static Task<ExperimentalPeerTransferSession> AcceptAsync(SslStream stream, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        Func<ReadOnlyMemory<byte>, int, CancellationToken, ValueTask<bool>> approveInbound, int maximumInboundTransferBytes, CancellationToken cancellationToken = default) =>
        CreateAsync(stream, options, certificateAuthorizer, approveInbound, maximumInboundTransferBytes, false, cancellationToken);

    /// <summary>Negotiates a transfer session on an explicitly host-attested connecting channel.</summary>
    public static Task<ExperimentalPeerTransferSession> ConnectTrustedAsync(TrustedPeerChannel channel, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        Func<ReadOnlyMemory<byte>, int, CancellationToken, ValueTask<bool>> approveInbound, int maximumInboundTransferBytes = MaximumTransferBytes, CancellationToken cancellationToken = default) =>
        CreateAsync(channel, options, certificateAuthorizer, approveInbound, maximumInboundTransferBytes, true, cancellationToken);

    /// <summary>Negotiates a transfer session on an explicitly host-attested accepting channel.</summary>
    public static Task<ExperimentalPeerTransferSession> AcceptTrustedAsync(TrustedPeerChannel channel, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        Func<ReadOnlyMemory<byte>, int, CancellationToken, ValueTask<bool>> approveInbound, int maximumInboundTransferBytes = MaximumTransferBytes, CancellationToken cancellationToken = default) =>
        CreateAsync(channel, options, certificateAuthorizer, approveInbound, maximumInboundTransferBytes, false, cancellationToken);

    private static async Task<ExperimentalPeerTransferSession> CreateAsync(object stream, PeerTransferSessionOptions options,
        Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>> certificateAuthorizer,
        Func<ReadOnlyMemory<byte>, int, CancellationToken, ValueTask<bool>> approveInbound, int maximumInboundTransferBytes, bool initiator, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(certificateAuthorizer);
        ArgumentNullException.ThrowIfNull(approveInbound);
        options.Validate();
        if (options.Authorizer is null) throw new ArgumentException("Host session authorization is required.", nameof(options));
        if (maximumInboundTransferBytes is < 1 or > HardMaximumTransferBytes) throw new ArgumentOutOfRangeException(nameof(maximumInboundTransferBytes));
        var effective = options with { MaximumConcurrentTransfers = 2 };
        var config = new PeerTransferV2NegotiationOptions(effective, 2, Credits, FrameBytes, 2 * Credits * FrameBytes)
        { CertificateAuthorizer = certificateAuthorizer, ConcurrentTransfers = true, ReceiveTransferBytes = maximumInboundTransferBytes };
        TaskCompletionSource<int> negotiatedLimit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<bool> Approve(PeerTransferV2Id _, ReadOnlyMemory<byte> envelope, CancellationToken ct)
        {
            int limit = await negotiatedLimit.Task.WaitAsync(ct).ConfigureAwait(false);
            if (!TryParse(envelope, limit, out int length)) return false;
            return await approveInbound(envelope[8..].ToArray(), length, ct).ConfigureAwait(false);
        }
        var core = stream switch
        {
            SslStream tls => await PeerTransferV2SessionCore.CreateAsync(tls, config, initiator, Approve, token).ConfigureAwait(false),
            TrustedPeerChannel channel => await PeerTransferV2SessionCore.CreateAsync(channel, config, initiator, Approve, token).ConfigureAwait(false),
            _ => throw new ArgumentException("Unsupported channel.", nameof(stream))
        };
        var session = new ExperimentalPeerTransferSession(core, maximumInboundTransferBytes);
        negotiatedLimit.SetResult(session.MaximumNegotiatedTransferBytes);
        return session;
    }

    private static bool TryParse(ReadOnlyMemory<byte> envelope, int limit, out int length)
    {
        length = 0;
        if (envelope.Length < 8 || !envelope.Span[..4].SequenceEqual("TGB2"u8)) return false;
        length = BinaryPrimitives.ReadInt32BigEndian(envelope.Span[4..8]);
        return length >= 0 && length <= limit;
    }

    /// <summary>Requests an outbound transfer. A rejected offer throws IOException.</summary>
    /// <remarks>At most two transfers in either direction may be active, including pending approvals and retirement.
    /// A full capacity or sequence window throws InvalidOperationException without waiting; a peer at capacity
    /// may reject an offer. Cancellation after open admission closes the session. Metadata is opaque and copied.</remarks>
    public async Task<ExperimentalPeerTransferSender> OpenAsync(ReadOnlyMemory<byte> metadata, int length, CancellationToken cancellationToken = default)
    {
        if (metadata.Length > MaximumMetadataBytes) throw new ArgumentOutOfRangeException(nameof(metadata));
        if (length < 0 || length > MaximumNegotiatedTransferBytes) throw new ArgumentOutOfRangeException(nameof(length));
        byte[] envelope = new byte[8 + metadata.Length];
        "TGB2"u8.CopyTo(envelope);
        BinaryPrimitives.WriteInt32BigEndian(envelope.AsSpan(4, 4), length);
        metadata.CopyTo(envelope.AsMemory(8));
        return new(await core.OpenAsync(envelope, cancellationToken).ConfigureAwait(false), length, MaximumSendChunkBytes);
    }

    /// <summary>Accepts an already host-approved inbound transfer.</summary>
    public async ValueTask<ExperimentalPeerTransferReceiver> AcceptTransferAsync(CancellationToken cancellationToken = default)
    {
        var transfer = await core.AcceptAsync(cancellationToken).ConfigureAwait(false);
        var envelope = transfer.Metadata;
        if (!TryParse(envelope, MaximumNegotiatedTransferBytes, out int length)) throw new InvalidDataException("Invalid transfer metadata.");
        return new(transfer, envelope[8..].ToArray(), length);
    }
    /// <summary>Sends a bounded opaque control message; success confirms only a local write.</summary>
    public Task SendControlAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => core.SendControlAsync(message, cancellationToken);
    /// <summary>Reads a control message; concurrent readers compete for messages.</summary>
    public async ValueTask<ReadOnlyMemory<byte>> ReadControlAsync(CancellationToken cancellationToken = default) =>
        (await core.ReadControlAsync(cancellationToken).ConfigureAwait(false)).Payload;
    public ValueTask DisposeAsync() => core.DisposeAsync();
}

/// <summary>Receiver-selected terminal outcome after the ordered retirement handshake.</summary>
public enum ExperimentalPeerTransferOutcome { Completed, Cancelled, Failed }

/// <summary>Outbound transfer. Serialize calls when their relative ordering matters.</summary>
public sealed class ExperimentalPeerTransferSender
{
    private readonly PeerTransferV2SessionCore.Transfer transfer;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly int length, maximumChunk;
    private int sent;
    private bool stopped;
    internal ExperimentalPeerTransferSender(PeerTransferV2SessionCore.Transfer transfer, int length, int maximumChunk)
    { this.transfer = transfer; this.length = length; this.maximumChunk = maximumChunk; }

    /// <summary>Sends a nonempty chunk. Success confirms only the local write, not remote receipt.</summary>
    /// <remarks>Cancellation before admission does not send; an admitted write cannot be retracted.
    /// Do not modify the buffer until this task completes. Concurrent calls are serialized without a
    /// guaranteed order. Failure after admission closes the session.</remarks>
    public async Task SendAsync(ReadOnlyMemory<byte> chunk, CancellationToken cancellationToken = default)
    {
        if (chunk.IsEmpty || chunk.Length > maximumChunk) throw new ArgumentOutOfRangeException(nameof(chunk));
        await serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (stopped) throw new InvalidOperationException("Transfer is stopped.");
            if (chunk.Length > length - sent) throw new InvalidOperationException("Transfer length exceeded.");
            await transfer.SendAsync(chunk, cancellationToken).ConfigureAwait(false);
            sent += chunk.Length;
        }
        finally { serial.Release(); }
    }

    /// <summary>Finishes sending after exactly the declared length; the receiver selects the outcome.</summary>
    public async Task FinishAsync(CancellationToken cancellationToken = default)
    {
        await serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (stopped || sent != length) throw new InvalidOperationException("Transfer is stopped or incomplete.");
            transfer.SenderComplete(); stopped = true;
        }
        finally { serial.Release(); }
    }

    /// <summary>Requests cancellation; an already selected receiver outcome takes precedence.</summary>
    /// <remarks>The request is ordered with frame admission and can interrupt a credit-blocked send.
    /// A send already admitted may still complete. Competing end requests have one winner.</remarks>
    public void Cancel() => transfer.Cancel();
    /// <summary>Requests failure with the same ordering as cancellation.</summary>
    public void Fail() => transfer.Fail();
    /// <summary>Waits for the receiver-selected outcome and local retirement; cancellation only cancels this wait.</summary>
    public async Task<ExperimentalPeerTransferOutcome> WaitForOutcomeAsync(CancellationToken cancellationToken = default) =>
        ExperimentalPeerTransferReceiver.Convert(await transfer.WaitRetiredAsync(cancellationToken).ConfigureAwait(false));
}

/// <summary>Inbound transfer whose host must verify content integrity before completing it.</summary>
public sealed class ExperimentalPeerTransferReceiver
{
    private readonly PeerTransferV2SessionCore.Transfer transfer;
    private readonly byte[] metadata;
    private readonly SemaphoreSlim serial = new(1, 1);
    private int received, leases;
    private bool end;
    internal ExperimentalPeerTransferReceiver(PeerTransferV2SessionCore.Transfer transfer, byte[] metadata, int length)
    { this.transfer = transfer; this.metadata = metadata; Length = length; }
    public ReadOnlyMemory<byte> Metadata => metadata.ToArray();
    public int Length { get; }

    /// <summary>Reads an owned lease, or null at end of sender input. Dispose every lease promptly.</summary>
    /// <remarks>Do not retain a memory view after lease disposal. The receiver must validate integrity
    /// and authorization itself; TLS does not establish application-level content integrity or durability.</remarks>
    public async ValueTask<ExperimentalPeerTransferLease?> ReadAsync(CancellationToken cancellationToken = default)
    {
        await serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (end) return null;
            var lease = await transfer.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (lease is null)
            {
                await transfer.WaitSenderDoneAsync(cancellationToken).ConfigureAwait(false);
                if (received != Length) { transfer.Fail(); throw new InvalidDataException("Transfer length mismatch."); }
                end = true; return null;
            }
            if (lease.Memory.Length > Length - received)
            {
                lease.Dispose(); transfer.Fail(); throw new InvalidDataException("Transfer length exceeded.");
            }
            received += lease.Memory.Length;
            Interlocked.Increment(ref leases);
            return new(lease, transfer, () => Interlocked.Decrement(ref leases));
        }
        finally { serial.Release(); }
    }

    /// <summary>Completes only after reading end-of-input, releasing leases and verifying content.</summary>
    /// <remarks>The caller is responsible for validating integrity, current authorization and any durable
    /// application commit. This call does not perform or prove any of those checks.</remarks>
    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        await serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!end || Volatile.Read(ref leases) != 0) throw new InvalidOperationException("Read and release all data before completing.");
            transfer.Complete();
        }
        finally { serial.Release(); }
    }
    public void Cancel() => transfer.Cancel();
    /// <summary>Selects a failure outcome, for example after integrity verification fails.</summary>
    public void Fail() => transfer.Fail();
    /// <summary>Waits for local retirement; cancellation only cancels this wait.</summary>
    public async Task<ExperimentalPeerTransferOutcome> WaitForOutcomeAsync(CancellationToken cancellationToken = default) =>
        Convert(await transfer.WaitRetiredAsync(cancellationToken).ConfigureAwait(false));
    internal static ExperimentalPeerTransferOutcome Convert(PeerTransferV2TerminalOutcome outcome) => outcome switch
    {
        PeerTransferV2TerminalOutcome.Completed => ExperimentalPeerTransferOutcome.Completed,
        PeerTransferV2TerminalOutcome.Cancelled => ExperimentalPeerTransferOutcome.Cancelled,
        PeerTransferV2TerminalOutcome.Failed => ExperimentalPeerTransferOutcome.Failed,
        _ => throw new InvalidDataException("Missing terminal outcome.")
    };
}

/// <summary>Owned receive buffer. Disposing returns its flow-control credit.</summary>
public sealed class ExperimentalPeerTransferLease : IDisposable
{
    private PeerTransferV2CreditReceiveQueue.Lease? lease;
    private readonly PeerTransferV2SessionCore.Transfer transfer;
    private readonly Action released;
    internal ExperimentalPeerTransferLease(PeerTransferV2CreditReceiveQueue.Lease lease, PeerTransferV2SessionCore.Transfer transfer, Action released)
    { this.lease = lease; this.transfer = transfer; this.released = released; }
    public ReadOnlyMemory<byte> Memory => Volatile.Read(ref lease)?.Memory ?? throw new ObjectDisposedException(nameof(ExperimentalPeerTransferLease));
    public void Dispose()
    {
        var current = Interlocked.Exchange(ref lease, null);
        if (current is null) return;
        current.Dispose();
        try { transfer.ReturnCreditIfActive(); }
        finally { released(); }
    }
}
