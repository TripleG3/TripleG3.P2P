using System.Security.Cryptography.X509Certificates;

namespace TripleG3.P2P.Transfer;

/// <summary>A host-attested authenticated, confidential, integrity-protected duplex channel.</summary>
/// <remarks>
/// This is an explicit trust boundary, not a TLS implementation or a verifier. Only a trusted host
/// that performed mutual authentication may create it, using the actual peer certificate from that
/// very connection, never a certificate or identity supplied by application protocol frames. The host
/// must validate the transport, proof of possession and certificate chain as appropriate, keep the
/// stream exclusively owned, and ensure the indicated role is correct. The mandatory session and
/// certificate authorizers must still bind the peer to the intended identity. Construction does not
/// transfer ownership; an accepted session creation consumes this channel exactly once. Do not wrap
/// one stream in multiple channels or access it after consumption. Failed construction or precondition
/// checks leave the stream with the host. Stream disposal must complete promptly, be safe to call
/// repeatedly, and interrupt and release pending reads, writes and flushes, including operations that
/// ignore cancellation. Otherwise handshake cancellation or session teardown can hang indefinitely.
/// Host callbacks must also honor cancellation promptly; the library drains them before returning.
/// </remarks>
public sealed class TrustedPeerChannel
{
    private readonly Stream stream;
    private readonly byte[] certificate;
    private readonly bool initiator;
    private int consumed;

    /// <summary>Attests to a live channel and snapshots the remote peer's DER certificate.</summary>
    /// <param name="stream">Exclusively owned authenticated, confidential, integrity-protected duplex stream.</param>
    /// <param name="remoteCertificate">Actual authenticated peer certificate in DER form.</param>
    /// <param name="initiator">True for the connecting side, false for the accepting side.</param>
    public TrustedPeerChannel(Stream stream, ReadOnlyMemory<byte> remoteCertificate, bool initiator)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanWrite) throw new ArgumentException("A readable and writable duplex stream is required.", nameof(stream));
        if (remoteCertificate.IsEmpty || remoteCertificate.Length > 65536) throw new ArgumentException("A bounded peer certificate is required.", nameof(remoteCertificate));
        byte[] copy = remoteCertificate.ToArray();
        using var parsed = X509CertificateLoader.LoadCertificate(copy);
        if (!copy.AsSpan().SequenceEqual(parsed.RawData)) throw new ArgumentException("An exact DER certificate is required.", nameof(remoteCertificate));
        this.stream = stream;
        certificate = copy;
        this.initiator = initiator;
    }

    internal Stream Consume(bool expectedInitiator)
    {
        if (initiator != expectedInitiator || !stream.CanRead || !stream.CanWrite)
            throw new ArgumentException("A live duplex channel with the correct role is required.");
        if (Interlocked.Exchange(ref consumed, 1) != 0) throw new InvalidOperationException("The channel has already been consumed.");
        return stream;
    }

    internal Stream Stream => stream;
    internal byte[] CopyCertificate() => certificate.ToArray();
}
