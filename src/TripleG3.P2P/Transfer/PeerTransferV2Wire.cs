using System.Buffers.Binary;

namespace TripleG3.P2P.Transfer;

// Experimental framing; integrity and peer authentication require a validated TLS stream.
// A single writer must serialize frames; any uncertain write requires transport teardown. The
// session must validate each frame kind's payload and protocol state before dispatch.
internal enum PeerTransferV2FrameKind : byte
{
    Hello = 1, HelloReply = 2, Confirm = 3, ConfirmReply = 4,
    Open = 5, OpenAccepted = 6, OpenRejected = 7, Data = 8, Credit = 9,
    SenderCompleted = 10, TransferCompleted = 11, Cancel = 12, Failed = 13,
    Fence = 14, FenceAcknowledgement = 15, SessionControl = 16
}

internal readonly record struct PeerTransferV2Frame(PeerTransferV2FrameKind Kind, PeerTransferV2Id Id, ReadOnlyMemory<byte> Payload);

internal static class PeerTransferV2Wire
{
    internal const int HeaderBytes = 36;
    internal const int HardMaximumPayloadBytes = 16 * 1024 * 1024;
    private const uint Magic = 0x32544750;

    internal static async ValueTask WriteAsync(Stream stream, PeerTransferV2Frame frame, int maximumPayloadBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ValidateLimit(maximumPayloadBytes);
        ValidateFrame(frame.Kind, frame.Id, frame.Payload.Length, maximumPayloadBytes);
        byte[] header = new byte[HeaderBytes];
        BinaryPrimitives.WriteUInt32BigEndian(header, Magic);
        header[4] = PeerTransferV2State.Version;
        header[5] = (byte)frame.Kind;
        header[6] = (byte)frame.Id.Origin;
        frame.Id.Epoch.TryWriteBytes(header.AsSpan(8, 16));
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(24, 8), frame.Id.Sequence);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(32, 4), frame.Payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (!frame.Payload.IsEmpty) await stream.WriteAsync(frame.Payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<PeerTransferV2Frame> ReadAsync(Stream stream, int maximumPayloadBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ValidateLimit(maximumPayloadBytes);
        byte[] header = new byte[HeaderBytes];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32BigEndian(header) != Magic || header[4] != PeerTransferV2State.Version || header[7] != 0)
            throw new InvalidDataException("Invalid or unsupported v2 frame header.");
        var kind = (PeerTransferV2FrameKind)header[5];
        var id = new PeerTransferV2Id(new Guid(header.AsSpan(8, 16)), (PeerTransferV2Origin)header[6], BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(24, 8)));
        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(32, 4));
        ValidateFrame(kind, id, length, maximumPayloadBytes);
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return new(kind, id, payload);
    }

    // The caller assigns and persists strictly increasing update sequences in wire order.
    internal static byte[] EncodeCredit(ulong sequence, uint count)
    {
        if (sequence == 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        if (count == 0) throw new ArgumentOutOfRangeException(nameof(count));
        byte[] payload = new byte[PeerTransferV2SenderCredit.CreditPayloadBytes];
        BinaryPrimitives.WriteUInt64BigEndian(payload, sequence);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), count);
        return payload;
    }

    private static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > HardMaximumPayloadBytes) throw new ArgumentOutOfRangeException(nameof(limit));
    }

    private static void ValidateFrame(PeerTransferV2FrameKind kind, PeerTransferV2Id id, int length, int limit)
    {
        if (!Enum.IsDefined(kind) || length < 0 || length > limit) throw new InvalidDataException("Invalid v2 frame type or length.");
        if (kind is >= PeerTransferV2FrameKind.Hello and <= PeerTransferV2FrameKind.ConfirmReply)
        {
            if (id != default) throw new InvalidDataException("Handshake frames cannot carry transfer identities.");
        }
        else if (id.Epoch == Guid.Empty || id.Sequence == 0 || id.Origin is not (PeerTransferV2Origin.Initiator or PeerTransferV2Origin.Acceptor))
            throw new InvalidDataException("Invalid v2 transfer identity.");
    }
}
