using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

public sealed class TrustedPeerChannelTests
{
    private static PeerTransferSessionOptions Options(Guid id, string local, string remote, bool allow = true) =>
        new(id, local, remote, "grant") { Authorizer = new Authorizer(allow) };
    private sealed class Authorizer(bool allow) : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) =>
            ValueTask.FromResult(allow ? PeerTransferSessionAuthorization.Allow() : PeerTransferSessionAuthorization.Deny("denied"));
    }

    [Fact]
    public async Task Host_attested_wrappers_exchange_controls_and_preserve_certificate_snapshot_and_lifetime()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        byte[] aEvidence = pair.BCertificate.RawData.ToArray(), bEvidence = pair.ACertificate.RawData.ToArray();
        using var handshake = new CancellationTokenSource();
        var aChannel = new TrustedPeerChannel(pair.A, aEvidence, true);
        var bChannel = new TrustedPeerChannel(pair.B, bEvidence, false);
        Array.Clear(aEvidence); Array.Clear(bEvidence);
        ValueTask<bool> CheckA(PeerTransferSessionHello hello, ReadOnlyMemory<byte> cert, CancellationToken _) =>
            ValueTask.FromResult(hello.SenderDeviceId == "b" && cert.Span.SequenceEqual(pair.BCertificate.RawData));
        ValueTask<bool> CheckB(PeerTransferSessionHello hello, ReadOnlyMemory<byte> cert, CancellationToken _) =>
            ValueTask.FromResult(hello.SenderDeviceId == "a" && cert.Span.SequenceEqual(pair.ACertificate.RawData));
        var at = ExperimentalPeerControlSession.ConnectTrustedAsync(aChannel, Options(pair.Id, "a", "b"), CheckA, cancellationToken: handshake.Token);
        var bt = ExperimentalPeerControlSession.AcceptTrustedAsync(bChannel, Options(pair.Id, "b", "a"), CheckB, cancellationToken: deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        handshake.Cancel();
        Assert.Equal(a.ConnectionId, b.ConnectionId);
        await a.SendAsync(new byte[] { 1 }, deadline.Token);
        await b.SendAsync(new byte[] { 2 }, deadline.Token);
        Assert.Equal(new byte[] { 1 }, (await b.ReadAsync(deadline.Token)).ToArray());
        Assert.Equal(new byte[] { 2 }, (await a.ReadAsync(deadline.Token)).ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExperimentalPeerControlSession.ConnectTrustedAsync(aChannel, Options(pair.Id, "a", "b"), CheckA));
        await a.DisposeAsync();
        Assert.False(pair.A.CanRead);
    }

    [Fact]
    public async Task Trusted_channel_interoperates_with_existing_ssl_entry_point()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerControlSession.ConnectTrustedAsync(new(pair.A, pair.BCertificate.RawData, true), Options(pair.Id, "a", "b"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.BCertificate.RawData)), cancellationToken: deadline.Token);
        var bt = ExperimentalPeerControlSession.AcceptAsync(pair.B.Tls, Options(pair.Id, "b", "a"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.ACertificate.RawData)), cancellationToken: deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        await a.SendAsync(new byte[] { 42 }, deadline.Token);
        Assert.Equal(new byte[] { 42 }, (await b.ReadAsync(deadline.Token)).ToArray());
    }

    [Fact]
    public async Task Trusted_channel_rejects_v1_without_fallback()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var connecting = ExperimentalPeerControlSession.ConnectTrustedAsync(new(pair.A, pair.BCertificate.RawData, true), Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        var hello = await PeerTransferV2Wire.ReadAsync(pair.B, 8192, deadline.Token);
        using MemoryStream buffer = new();
        await PeerTransferV2Wire.WriteAsync(buffer, new(PeerTransferV2FrameKind.HelloReply, default, hello.Payload), 8192, deadline.Token);
        byte[] frame = buffer.ToArray(); frame[4] = 1;
        await pair.B.WriteAsync(frame, deadline.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => connecting);
        Assert.False(pair.A.CanRead);
    }

    [Fact]
    public async Task Trusted_transfer_channel_supports_binary_transfer()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectTrustedAsync(new(pair.A, pair.BCertificate.RawData, true), Options(pair.Id, "a", "b"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.BCertificate.RawData)), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptTrustedAsync(new(pair.B, pair.ACertificate.RawData, false), Options(pair.Id, "b", "a"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.ACertificate.RawData)), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var sender = await a.OpenAsync(new byte[] { 9 }, 3, deadline.Token);
        var receiver = await b.AcceptTransferAsync(deadline.Token);
        await sender.SendAsync(new byte[] { 1, 2, 3 }, deadline.Token);
        await sender.FinishAsync(deadline.Token);
        using (var lease = await receiver.ReadAsync(deadline.Token)) Assert.Equal(new byte[] { 1, 2, 3 }, lease!.Memory.ToArray());
        Assert.Null(await receiver.ReadAsync(deadline.Token));
        await receiver.CompleteAsync(deadline.Token);
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await sender.WaitForOutcomeAsync(deadline.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejected_certificate_or_session_fails_closed(bool rejectCertificate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerControlSession.ConnectTrustedAsync(new(pair.A, pair.BCertificate.RawData, true), Options(pair.Id, "a", "b", rejectCertificate), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(rejectCertificate ? pair.ACertificate.RawData : pair.BCertificate.RawData)), cancellationToken: deadline.Token);
        var bt = ExperimentalPeerControlSession.AcceptTrustedAsync(new(pair.B, pair.ACertificate.RawData, false), Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(at, bt).WaitAsync(deadline.Token));
        Assert.IsType<UnauthorizedAccessException>(await Record.ExceptionAsync(() => at));
        Assert.False(bt.IsCompletedSuccessfully);
        Assert.False(pair.A.CanRead);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Acceptor_rejection_fails_both_sides(bool rejectCertificate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerControlSession.ConnectTrustedAsync(new(pair.A, pair.BCertificate.RawData, true), Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        var bt = ExperimentalPeerControlSession.AcceptTrustedAsync(new(pair.B, pair.ACertificate.RawData, false), Options(pair.Id, "b", "a", rejectCertificate), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(rejectCertificate ? pair.BCertificate.RawData : pair.ACertificate.RawData)), cancellationToken: deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(at, bt).WaitAsync(deadline.Token));
        Assert.IsType<UnauthorizedAccessException>(await Record.ExceptionAsync(() => bt));
        Assert.False(at.IsCompletedSuccessfully);
        Assert.False(pair.A.CanRead); Assert.False(pair.B.CanRead);
    }

    [Fact]
    public async Task Mismatched_identity_and_cancelled_handshake_close_owned_stream()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using (var pair = await Pair.CreateAsync(deadline.Token))
        {
            var at = ExperimentalPeerControlSession.ConnectTrustedAsync(new(pair.A, pair.BCertificate.RawData, true), Options(pair.Id, "a", "wrong"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
            var bt = ExperimentalPeerControlSession.AcceptTrustedAsync(new(pair.B, pair.ACertificate.RawData, false), Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
            await Record.ExceptionAsync(() => Task.WhenAll(at, bt).WaitAsync(deadline.Token));
            Assert.False(at.IsCompletedSuccessfully); Assert.False(bt.IsCompletedSuccessfully);
            Assert.False(pair.A.CanRead); Assert.False(pair.B.CanRead);
        }
        await using (var pair = await Pair.CreateAsync(deadline.Token))
        {
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExperimentalPeerControlSession.ConnectTrustedAsync(new(pair.A, pair.BCertificate.RawData, true), Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: cancelled.Token));
            Assert.False(pair.A.CanRead);
        }
    }

    [Fact]
    public async Task Malformed_evidence_and_invalid_preconditions_leave_stream_owned_by_host()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        Assert.ThrowsAny<CryptographicException>(() => new TrustedPeerChannel(pair.A, new byte[] { 1, 2, 3 }, true));
        Assert.Throws<ArgumentException>(() => new TrustedPeerChannel(pair.A, ReadOnlyMemory<byte>.Empty, true));
        byte[] trailing = [.. pair.BCertificate.RawData, 1];
        Assert.ThrowsAny<Exception>(() => new TrustedPeerChannel(pair.A, trailing, true));
        Assert.Throws<ArgumentException>(() => new TrustedPeerChannel(pair.A, new byte[65537], true));
        Assert.True(pair.A.CanRead);
        var channel = new TrustedPeerChannel(pair.A, pair.BCertificate.RawData, false);
        await Assert.ThrowsAsync<ArgumentException>(() => ExperimentalPeerControlSession.ConnectTrustedAsync(channel, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true)));
        Assert.True(pair.A.CanRead);
        var valid = new TrustedPeerChannel(pair.A, pair.BCertificate.RawData, true);
        await Assert.ThrowsAsync<ArgumentNullException>(() => ExperimentalPeerControlSession.ConnectTrustedAsync(valid, Options(pair.Id, "a", "b"), null!));
        Assert.True(pair.A.CanRead);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExperimentalPeerControlSession.ConnectTrustedAsync(valid, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: cancelled.Token));
        Assert.False(pair.A.CanRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocked_non_cancellable_read_is_interrupted_by_cancellation_or_timeout(bool timeout)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        using var cancellation = new CancellationTokenSource();
        var stream = new BlockingStream(pair.B, blockRead: true);
        var options = Options(pair.Id, "b", "a") with { HandshakeTimeout = timeout ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(30) };
        var task = ExperimentalPeerControlSession.AcceptTrustedAsync(new(stream, pair.ACertificate.RawData, false), options, (_, _, _) => ValueTask.FromResult(true), cancellationToken: cancellation.Token);
        try
        {
            await stream.Entered.Task.WaitAsync(deadline.Token);
            if (!timeout) cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(1, stream.Disposals);
            Assert.False(stream.CanRead);
        }
        finally { stream.Release(); await Record.ExceptionAsync(() => task.WaitAsync(deadline.Token)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Noncancellable_final_write_is_interrupted_by_cancellation_or_timeout(bool timeout)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        using var cancellation = new CancellationTokenSource();
        var stream = new BlockingStream(pair.B, blockRead: false);
        var options = Options(pair.Id, "b", "a") with { HandshakeTimeout = timeout ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30) };
        var at = ExperimentalPeerControlSession.ConnectTrustedAsync(new(pair.A, pair.BCertificate.RawData, true), Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        var bt = ExperimentalPeerControlSession.AcceptTrustedAsync(new(stream, pair.ACertificate.RawData, false), options, (_, _, _) => ValueTask.FromResult(true), cancellationToken: cancellation.Token);
        try
        {
            await stream.Entered.Task.WaitAsync(deadline.Token);
            if (!timeout) cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bt.WaitAsync(deadline.Token));
            Assert.Equal(1, stream.Disposals);
        }
        finally
        {
            stream.Release();
            await Record.ExceptionAsync(() => bt.WaitAsync(deadline.Token));
            var a = await at.WaitAsync(deadline.Token);
            await a.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_write_cancellation_race_never_returns_a_disposed_session(bool cancelBeforeCompletion)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        using var cancellation = new CancellationTokenSource();
        var stream = new BlockingStream(pair.B, blockRead: false);
        var at = ExperimentalPeerControlSession.ConnectTrustedAsync(new(pair.A, pair.BCertificate.RawData, true), Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        var bt = ExperimentalPeerControlSession.AcceptTrustedAsync(new(stream, pair.ACertificate.RawData, false), Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: cancellation.Token);
        bool peerDisposed = false;
        try
        {
            await stream.Entered.Task.WaitAsync(deadline.Token);
            var a = await at.WaitAsync(deadline.Token);
            if (cancelBeforeCompletion)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bt.WaitAsync(deadline.Token));
                Assert.Equal(1, stream.Disposals);
            }
            else
            {
                stream.Release();
                var b = await bt.WaitAsync(deadline.Token);
                cancellation.Cancel();
                Assert.Equal(0, stream.Disposals);
                await a.SendAsync(new byte[] { 7 }, deadline.Token);
                Assert.Equal(new byte[] { 7 }, (await b.ReadAsync(deadline.Token)).ToArray());
                await b.DisposeAsync();
                peerDisposed = true;
            }
        }
        finally
        {
            stream.Release();
            if (bt.IsCompletedSuccessfully) { if (!peerDisposed) await (await bt).DisposeAsync(); }
            else await Record.ExceptionAsync(() => bt.WaitAsync(deadline.Token));
            if (at.IsCompletedSuccessfully) await (await at).DisposeAsync();
            else await Record.ExceptionAsync(() => at.WaitAsync(deadline.Token));
        }
        Assert.True(stream.Disposals >= 1);
    }

    private sealed class BlockingStream(Stream inner, bool blockRead) : Stream
    {
        private readonly TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int disposals;
        private int writes;
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals => Volatile.Read(ref disposals);
        public void Release() => release.TrySetResult(true);
        public override bool CanRead => disposals == 0 && inner.CanRead;
        public override bool CanWrite => disposals == 0 && inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (blockRead) { Entered.TrySetResult(true); await release.Task; throw new ObjectDisposedException(nameof(BlockingStream)); }
            return await inner.ReadAsync(buffer, token);
        }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await inner.WriteAsync(buffer, token);
            if (!blockRead && Interlocked.Increment(ref writes) == 4)
            { Entered.TrySetResult(true); await release.Task; }
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Increment(ref disposals) == 1) { Release(); inner.Dispose(); }
            base.Dispose(disposing);
        }
    }

    // Represents a trusted host's transport adapter without exposing SslStream to P2P.
    private sealed class HostStream(Stream inner) : Stream
    {
        public SslStream Tls => (SslStream)inner;
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => inner.ReadAsync(buffer, token);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => inner.WriteAsync(buffer, token);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    private sealed class Pair(TcpListener listener, TcpClient client, TcpClient server, X509Certificate2 aCertificate, X509Certificate2 bCertificate, HostStream a, HostStream b) : IAsyncDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public X509Certificate2 ACertificate => aCertificate;
        public X509Certificate2 BCertificate => bCertificate;
        public HostStream A => a;
        public HostStream B => b;
        public static async Task<Pair> CreateAsync(CancellationToken token)
        {
            static X509Certificate2 Certificate(string name)
            {
                using RSA key = RSA.Create(2048);
                var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
                return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            }
            var ac = Certificate("a"); var bc = Certificate("b");
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var client = new TcpClient(); await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            var server = await listener.AcceptTcpClientAsync(token);
            var a = new SslStream(client.GetStream(), false, (_, cert, _, _) => cert is not null && cert.GetRawCertData().AsSpan().SequenceEqual(bc.RawData));
            var b = new SslStream(server.GetStream(), false, (_, cert, _, _) => cert is not null && cert.GetRawCertData().AsSpan().SequenceEqual(ac.RawData));
            await Task.WhenAll(a.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "b", ClientCertificates = new X509CertificateCollection { ac } }, token), b.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = bc, ClientCertificateRequired = true }, token));
            Assert.Equal(bc.RawData, a.RemoteCertificate!.GetRawCertData());
            Assert.Equal(ac.RawData, b.RemoteCertificate!.GetRawCertData());
            return new(listener, client, server, ac, bc, new(a), new(b));
        }
        public ValueTask DisposeAsync() { a.Dispose(); b.Dispose(); client.Dispose(); server.Dispose(); listener.Stop(); aCertificate.Dispose(); bCertificate.Dispose(); return ValueTask.CompletedTask; }
    }
}
