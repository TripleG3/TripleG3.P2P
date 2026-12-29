using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TripleG3.P2P.Transfer;

/// <summary>An explicitly registered wire identifier and JSON contract.</summary>
/// <remarks>Contract metadata, including any configured polymorphism and converters, is trusted host code.</remarks>
public sealed class ExperimentalPeerMessageRegistration
{
    private ExperimentalPeerMessageRegistration(ushort id, Type type, Func<object, byte[]> encode, Func<ReadOnlyMemory<byte>, object> decode)
    { Id = id; Type = type; Encode = encode; Decode = decode; }

    internal ushort Id { get; }
    internal Type Type { get; }
    internal Func<object, byte[]> Encode { get; }
    internal Func<ReadOnlyMemory<byte>, object> Decode { get; }

    /// <summary>Registers a nonzero application-defined identifier and its exact CLR type.</summary>
    public static ExperimentalPeerMessageRegistration Create<T>(ushort id, JsonTypeInfo<T> contract) where T : notnull
    {
        if (id == 0) throw new ArgumentOutOfRangeException(nameof(id));
        ArgumentNullException.ThrowIfNull(contract);
        return new(id, typeof(T), value =>
        {
            using var stream = new BoundedMessageStream();
            JsonSerializer.Serialize(stream, (T)value, contract);
            return stream.ToArray();
        }, bytes => JsonSerializer.Deserialize(bytes.Span, contract) is { } result
            ? result : throw new InvalidDataException("A typed message cannot be null."));
    }

    private sealed class BoundedMessageStream : MemoryStream
    {
        private const int Limit = 4094;
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > Limit - Length) throw new InvalidDataException("Typed message exceeds the control limit.");
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > Limit - Length) throw new InvalidDataException("Typed message exceeds the control limit.");
            base.Write(buffer);
        }
    }
}

/// <summary>A decoded message whose type was selected solely from the host's registration map.</summary>
public sealed record ExperimentalPeerTypedMessage(ushort Id, object Value);

/// <summary>Typed JSON controls over an existing experimental authenticated peer session.</summary>
/// <remarks>
/// This adapter does not own the session, read loop, authorization, application validation, or disposal.
/// Use one coordinated control reader per session: concurrent raw or typed reads compete for messages.
/// Both peers must agree on IDs and JSON contracts. Each control contains a two-byte big-endian ID followed
/// by UTF-8 JSON. Unknown IDs and invalid payloads are rejected, not dispatched. Hosts should reserve this
/// control channel for this format or explicitly coordinate any other reader and protocol.
/// Controls are bounded by the session's negotiated peer limit (at most 4096 bytes including the two-byte ID).
/// A successful send is only a local write; it does not prove receipt, processing or durable delivery.
/// Cancellation follows the underlying session: an admitted send cannot be retracted.
/// </remarks>
public sealed class ExperimentalPeerTypedMessaging
{
    private const int MaximumRegistrations = 128;
    private readonly Dictionary<ushort, ExperimentalPeerMessageRegistration> byId = new();
    private readonly Dictionary<Type, ExperimentalPeerMessageRegistration> byType = new();
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task> send;
    private readonly Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> read;

    /// <summary>Adapts a control-only session without taking ownership.</summary>
    public ExperimentalPeerTypedMessaging(ExperimentalPeerControlSession session, IEnumerable<ExperimentalPeerMessageRegistration> registrations)
        : this((session ?? throw new ArgumentNullException(nameof(session))).SendAsync, session.ReadAsync, registrations) { }

    /// <summary>Adapts the control channel of a transfer session without taking ownership.</summary>
    public ExperimentalPeerTypedMessaging(ExperimentalPeerTransferSession session, IEnumerable<ExperimentalPeerMessageRegistration> registrations)
        : this((session ?? throw new ArgumentNullException(nameof(session))).SendControlAsync, session.ReadControlAsync, registrations) { }

    private ExperimentalPeerTypedMessaging(Func<ReadOnlyMemory<byte>, CancellationToken, Task> send,
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> read, IEnumerable<ExperimentalPeerMessageRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        this.send = send;
        this.read = read;
        foreach (var registration in registrations)
        {
            if (registration is null) throw new ArgumentException("Registrations cannot contain null.", nameof(registrations));
            if (byId.Count == MaximumRegistrations) throw new ArgumentException("Too many registrations.", nameof(registrations));
            if (!byId.TryAdd(registration.Id, registration) || !byType.TryAdd(registration.Type, registration))
                throw new ArgumentException("Message IDs and CLR types must be unique.", nameof(registrations));
        }
        if (byId.Count == 0) throw new ArgumentException("At least one registration is required.", nameof(registrations));
    }

    /// <summary>Serializes the exact registered generic type and writes one control.</summary>
    public Task SendAsync<T>(T message, CancellationToken cancellationToken = default) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        if (!byType.TryGetValue(typeof(T), out var registration) || message.GetType() != typeof(T))
            throw new ArgumentException("The exact message type is not registered.", nameof(message));
        byte[] json = registration.Encode(message);
        byte[] frame = new byte[2 + json.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame, registration.Id);
        json.CopyTo(frame, 2);
        return send(frame, cancellationToken);
    }

    /// <summary>Reads and decodes one control. Invalid or unregistered controls throw <see cref="InvalidDataException"/>.</summary>
    public async ValueTask<ExperimentalPeerTypedMessage> ReadAsync(CancellationToken cancellationToken = default)
    {
        ReadOnlyMemory<byte> frame = await read(cancellationToken).ConfigureAwait(false);
        if (frame.Length is < 3 or > 4096) throw new InvalidDataException("Invalid typed message length.");
        ushort id = BinaryPrimitives.ReadUInt16BigEndian(frame.Span);
        if (!byId.TryGetValue(id, out var registration)) throw new InvalidDataException("Unregistered typed message ID.");
        try { return new(id, registration.Decode(frame[2..])); }
        catch (JsonException exception) { throw new InvalidDataException("Invalid typed message JSON.", exception); }
    }
}
