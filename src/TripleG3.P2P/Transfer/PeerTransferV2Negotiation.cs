using System.Buffers.Binary;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;

namespace TripleG3.P2P.Transfer;

internal sealed record PeerTransferV2NegotiationOptions(
    PeerTransferSessionOptions Session, int SequenceWindow, int ReceiveCredits, int ReceiveFrameBytes, long ReceiveBudgetBytes)
{
    // The callback receives a copy of the actual remote TLS certificate, not peer-supplied claims.
    internal Func<PeerTransferSessionHello, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>>? CertificateAuthorizer { get; init; }
    internal int ReceiveControlBytes { get; init; } = 4096;
    internal bool ConcurrentTransfers { get; init; }
    internal int? ReceiveTransferBytes { get; init; }
    // Internal synchronization probes for deterministic transport-race tests.
    internal Func<PeerTransferV2Frame, CancellationToken, ValueTask>? AfterFrameWrite { get; init; }
    internal Action? OpenReadObserver { get; init; }
}

internal sealed record PeerTransferV2Negotiated(
    PeerTransferV2State State, int RemoteCredits, int RemoteFrameBytes, long RemoteBudgetBytes,
    int RemoteMaximumActiveTransfers, int RemoteSequenceWindow, int RemoteControlBytes, int? RemoteTransferBytes);

// Unregistered foundation. The host must validate and bind the TLS peer certificate to the intended
// remote device; IsMutuallyAuthenticated and authorizer-supplied IDs do not prove that binding.
// Null/session validation, missing authorizer and TLS precondition failures leave ownership with the
// caller. Once those checks pass, this method owns the stream, even if limit validation or handshake
// fails. A successful final write is not proof that the peer received it or stayed connected.
// Host callbacks must complete promptly on cancellation; negotiation drains them rather than
// returning while host code may still have effects, so an uncooperative callback can delay teardown.
internal static class PeerTransferV2Negotiation
{
    private const int MaximumHandshakePayload = 8192;
    private const uint SessionControlCapability = 1;
    private const uint ConcurrentTransfersCapability = 2;
    private const uint TransferLimitCapability = 4;
    internal const int MaximumControlBytes = 4096;
    private const int MaximumTextBytes = 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private sealed record Hello(Guid SessionId, string Sender, string Receiver, string Grant, PeerTransferV2Offer Offer, int Credits, int FrameBytes, long Budget, uint Capabilities, int ControlBytes, int? TransferBytes);

    internal static async Task<PeerTransferV2Negotiated> NegotiateAsync(
        SslStream stream, PeerTransferV2NegotiationOptions options, bool initiator, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Session);
        options.Session.Validate();
        if (options.Session.Authorizer is null) throw new ArgumentException("A host authorizer is required.", nameof(options));
        if (!stream.IsAuthenticated || !stream.IsEncrypted || !stream.IsSigned || !stream.IsMutuallyAuthenticated ||
            !stream.CanRead || !stream.CanWrite || stream.IsServer == initiator)
            throw new ArgumentException("A mutually authenticated TLS stream with the correct role is required.", nameof(stream));
        return await NegotiateOwnedAsync(stream, options, initiator, () => stream.RemoteCertificate?.GetRawCertData(), cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<PeerTransferV2Negotiated> NegotiateAsync(
        TrustedPeerChannel channel, PeerTransferV2NegotiationOptions options, bool initiator, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Session);
        options.Session.Validate();
        if (options.Session.Authorizer is null) throw new ArgumentException("A host authorizer is required.", nameof(options));
        Stream stream = channel.Consume(initiator);
        return await NegotiateOwnedAsync(stream, options, initiator, channel.CopyCertificate, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PeerTransferV2Negotiated> NegotiateOwnedAsync(
        Stream stream, PeerTransferV2NegotiationOptions options, bool initiator, Func<byte[]?> peerCertificate, CancellationToken cancellationToken)
    {
        HandshakeOwnership? ownership = null;
        CancellationTokenSource? timeout = null;
        bool inHostCallback = false;
        try
        {
            timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ownership = new HandshakeOwnership(stream, timeout.Token);
            timeout.CancelAfter(options.Session.HandshakeTimeout);
            timeout.Token.ThrowIfCancellationRequested();
            uint capabilities = SessionControlCapability | (options.ConcurrentTransfers ? ConcurrentTransfersCapability : 0) |
                (options.ReceiveTransferBytes.HasValue ? TransferLimitCapability : 0);
            ValidateLimits(options.SequenceWindow, options.ReceiveCredits, options.ReceiveFrameBytes, options.ReceiveBudgetBytes, capabilities, options.ReceiveControlBytes, options.ReceiveTransferBytes);
            var local = new Hello(options.Session.SessionId, options.Session.LocalDeviceId, options.Session.RemoteDeviceId,
                options.Session.SessionGrant, new PeerTransferV2Offer(2, Guid.NewGuid(), options.Session.MaximumConcurrentTransfers, options.SequenceWindow),
                options.ReceiveCredits, options.ReceiveFrameBytes, options.ReceiveBudgetBytes, capabilities, options.ReceiveControlBytes, options.ReceiveTransferBytes);
            byte[] localPayload = Encode(local);
            Hello remote;
            byte[] initiatorPayload, acceptorPayload;
            if (initiator)
            {
                initiatorPayload = localPayload;
                await Send(stream, PeerTransferV2FrameKind.Hello, localPayload, timeout.Token).ConfigureAwait(false);
                acceptorPayload = await Receive(stream, PeerTransferV2FrameKind.HelloReply, timeout.Token).ConfigureAwait(false);
                remote = Decode(acceptorPayload);
            }
            else
            {
                initiatorPayload = await Receive(stream, PeerTransferV2FrameKind.Hello, timeout.Token).ConfigureAwait(false);
                remote = Decode(initiatorPayload);
                acceptorPayload = localPayload;
            }
            ValidateRemote(remote, options);
            var hello = new PeerTransferSessionHello(remote.SessionId, remote.Sender, remote.Receiver, remote.Grant);
            var authorizer = options.Session.Authorizer ?? throw new ArgumentException("A host authorizer is required.", nameof(options));
            inHostCallback = true;
            var authorization = await authorizer.AuthorizeAsync(hello, timeout.Token).ConfigureAwait(false);
            inHostCallback = false;
            timeout.Token.ThrowIfCancellationRequested();
            if (!authorization.Accepted) throw new UnauthorizedAccessException("Remote peer was not authorized.");
            if (options.CertificateAuthorizer is { } certificateAuthorizer)
            {
                byte[] certificate = peerCertificate()
                    ?? throw new UnauthorizedAccessException("Remote TLS certificate is missing.");
                inHostCallback = true;
                bool accepted = await certificateAuthorizer(hello, certificate, timeout.Token).ConfigureAwait(false);
                inHostCallback = false;
                timeout.Token.ThrowIfCancellationRequested();
                if (!accepted) throw new UnauthorizedAccessException("Remote TLS certificate was not authorized.");
            }
            if (!initiator) await Send(stream, PeerTransferV2FrameKind.HelloReply, localPayload, timeout.Token).ConfigureAwait(false);
            var state = PeerTransferV2State.Create(options.Session.SessionId,
                initiator ? PeerTransferV2Origin.Initiator : PeerTransferV2Origin.Acceptor,
                initiator ? local.Offer : remote.Offer, initiator ? remote.Offer : local.Offer);
            byte[] transcript = Transcript(initiatorPayload, acceptorPayload);
            if (initiator)
            {
                await Send(stream, PeerTransferV2FrameKind.Confirm, transcript, timeout.Token).ConfigureAwait(false);
                VerifyTranscript(transcript, await Receive(stream, PeerTransferV2FrameKind.ConfirmReply, timeout.Token).ConfigureAwait(false));
            }
            else
            {
                VerifyTranscript(transcript, await Receive(stream, PeerTransferV2FrameKind.Confirm, timeout.Token).ConfigureAwait(false));
                await Send(stream, PeerTransferV2FrameKind.ConfirmReply, transcript, timeout.Token).ConfigureAwait(false);
            }
            ownership.Transfer();
            return new(state, remote.Credits, remote.FrameBytes, remote.Budget, remote.Offer.MaximumActiveTransfers, remote.Offer.SequenceWindow, remote.ControlBytes, remote.TransferBytes);
        }
        catch
        {
            if (!inHostCallback) timeout?.Token.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            if (ownership is null)
            {
                try { stream.Dispose(); } catch { }
            }
            else ownership.Dispose();
            timeout?.Dispose();
        }
    }

    // Exactly one owner closes the stream. Disposing the registration waits for a racing
    // cancellation callback before a successful handoff can return.
    private sealed class HandshakeOwnership : IDisposable
    {
        private readonly Stream stream;
        private readonly CancellationToken token;
        private readonly CancellationTokenRegistration registration;
        private int state; // 0 = handshake, 1 = closing/closed, 2 = transferred

        internal HandshakeOwnership(Stream stream, CancellationToken token)
        {
            this.stream = stream;
            this.token = token;
            registration = token.UnsafeRegister(static value => ((HandshakeOwnership)value!).Close(), this);
        }

        private void Close()
        {
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
            try { stream.Dispose(); }
            catch { }
        }

        internal void Transfer()
        {
            registration.Dispose();
            token.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref state, 2, 0) != 0)
                throw new OperationCanceledException(token);
        }

        public void Dispose()
        {
            registration.Dispose();
            Close();
        }
    }

    private static void ValidateRemote(Hello remote, PeerTransferV2NegotiationOptions options)
    {
        if (remote.SessionId != options.Session.SessionId ||
            !string.Equals(remote.Sender, options.Session.RemoteDeviceId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(remote.Receiver, options.Session.LocalDeviceId, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(remote.Grant) || remote.Offer.Version != 2 || remote.Offer.Nonce == Guid.Empty || remote.Offer.MaximumActiveTransfers is < 1 or > 1024)
            throw new InvalidDataException("Invalid v2 peer hello.");
        ValidateLimits(remote.Offer.SequenceWindow, remote.Credits, remote.FrameBytes, remote.Budget, remote.Capabilities, remote.ControlBytes, remote.TransferBytes);
        uint expected = SessionControlCapability | (options.ConcurrentTransfers ? ConcurrentTransfersCapability : 0) |
            (options.ReceiveTransferBytes.HasValue ? TransferLimitCapability : 0);
        if (remote.Capabilities != expected || (options.ConcurrentTransfers &&
            (remote.Offer.MaximumActiveTransfers != 2 || remote.Offer.SequenceWindow < 2 ||
             remote.Budget < (long)remote.Offer.MaximumActiveTransfers * remote.Credits * remote.FrameBytes)))
            throw new InvalidDataException("Incompatible concurrent-transfer limits.");
    }

    private static void ValidateLimits(int window, int credits, int frameBytes, long budget, uint capabilities, int controlBytes, int? transferBytes)
    {
        if (capabilities is not (SessionControlCapability or (SessionControlCapability | ConcurrentTransfersCapability) or (SessionControlCapability | ConcurrentTransfersCapability | TransferLimitCapability)) ||
            ((capabilities & TransferLimitCapability) != 0) != transferBytes.HasValue ||
            (transferBytes.HasValue && transferBytes is < 1 or > ExperimentalPeerTransferSession.HardMaximumTransferBytes) ||
            controlBytes is < 1 or > MaximumControlBytes || window is < 1 or > 1024 || credits is < 1 or > 1024 || frameBytes is < 1 or > PeerTransferV2Wire.HardMaximumPayloadBytes || budget < (long)credits * frameBytes)
            throw new InvalidDataException("Invalid v2 receive limits.");
    }

    private static byte[] Encode(Hello hello)
    {
        using MemoryStream output = new();
        using BinaryWriter writer = new(output, StrictUtf8, leaveOpen: true);
        writer.Write(hello.SessionId.ToByteArray());
        writer.Write(hello.Offer.Version);
        writer.Write(hello.Offer.Nonce.ToByteArray());
        writer.Write(hello.Offer.MaximumActiveTransfers);
        writer.Write(hello.Offer.SequenceWindow);
        writer.Write(hello.Credits);
        writer.Write(hello.FrameBytes);
        writer.Write(hello.Budget);
        writer.Write(hello.Capabilities);
        writer.Write(hello.ControlBytes);
        WriteText(writer, hello.Sender);
        WriteText(writer, hello.Receiver);
        WriteText(writer, hello.Grant);
        if (hello.TransferBytes.HasValue) writer.Write(hello.TransferBytes.Value);
        return output.ToArray();
    }

    private static Hello Decode(byte[] payload)
    {
        try
        {
            using MemoryStream input = new(payload, writable: false);
            using BinaryReader reader = new(input, StrictUtf8);
            Guid session = ReadGuid(reader);
            int version = reader.ReadInt32();
            Guid nonce = ReadGuid(reader);
            int capacity = reader.ReadInt32(), window = reader.ReadInt32(), credits = reader.ReadInt32(), frameBytes = reader.ReadInt32();
            long budget = reader.ReadInt64();
            uint capabilities = reader.ReadUInt32();
            int controlBytes = reader.ReadInt32();
            string sender = ReadText(reader), receiver = ReadText(reader), grant = ReadText(reader);
            int? transferBytes = (capabilities & TransferLimitCapability) != 0 ? reader.ReadInt32() : null;
            if (input.Position != input.Length) throw new InvalidDataException("Unexpected v2 hello trailing bytes.");
            return new(session, sender, receiver, grant, new(version, nonce, capacity, window), credits, frameBytes, budget, capabilities, controlBytes, transferBytes);
        }
        catch (Exception error) when (error is EndOfStreamException or DecoderFallbackException or ArgumentException)
        {
            throw new InvalidDataException("Malformed v2 hello.", error);
        }
    }

    private static Guid ReadGuid(BinaryReader reader)
    {
        byte[] bytes = reader.ReadBytes(16);
        if (bytes.Length != 16) throw new EndOfStreamException();
        return new Guid(bytes);
    }
    private static void WriteText(BinaryWriter writer, string value)
    {
        byte[] bytes = StrictUtf8.GetBytes(value);
        if (bytes.Length is < 1 or > MaximumTextBytes) throw new InvalidDataException("Invalid v2 hello text length.");
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }
    private static string ReadText(BinaryReader reader)
    {
        int length = reader.ReadUInt16();
        if (length is < 1 or > MaximumTextBytes) throw new InvalidDataException("Invalid v2 hello text length.");
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return StrictUtf8.GetString(bytes);
    }
    private static byte[] Transcript(byte[] initiator, byte[] acceptor)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("TripleG3.P2P.v2.handshake"u8);
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, initiator.Length);
        hash.AppendData(size);
        hash.AppendData(initiator);
        BinaryPrimitives.WriteInt32BigEndian(size, acceptor.Length);
        hash.AppendData(size);
        hash.AppendData(acceptor);
        return hash.GetHashAndReset();
    }
    private static void VerifyTranscript(byte[] expected, byte[] received)
    {
        if (!CryptographicOperations.FixedTimeEquals(expected, received)) throw new InvalidDataException("V2 handshake confirmation mismatch.");
    }
    private static async Task Send(Stream stream, PeerTransferV2FrameKind kind, byte[] payload, CancellationToken token) =>
        await PeerTransferV2Wire.WriteAsync(stream, new(kind, default, payload), MaximumHandshakePayload, token).ConfigureAwait(false);
    private static async Task<byte[]> Receive(Stream stream, PeerTransferV2FrameKind expected, CancellationToken token)
    {
        PeerTransferV2Frame frame = await PeerTransferV2Wire.ReadAsync(stream, MaximumHandshakePayload, token).ConfigureAwait(false);
        if (frame.Kind != expected) throw new InvalidDataException("Unexpected v2 handshake message.");
        return frame.Payload.ToArray();
    }
}
