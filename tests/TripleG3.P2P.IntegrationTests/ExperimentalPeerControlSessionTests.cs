using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

public sealed class ExperimentalPeerControlSessionTests
{
    [Fact]
    public async Task Public_sessions_exchange_bounded_messages_and_dispose_owned_streams()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var optionsA = Options(pair.Id, "a", "b");
        var optionsB = Options(pair.Id, "b", "a");
        ValueTask<bool> Validate(PeerTransferSessionHello hello, ReadOnlyMemory<byte> certificate, CancellationToken _) =>
            ValueTask.FromResult(certificate.Span.SequenceEqual(pair.Certificate.RawData));
        var aTask = ExperimentalPeerControlSession.ConnectAsync(pair.A, optionsA, Validate, 16, deadline.Token);
        var bTask = ExperimentalPeerControlSession.AcceptAsync(pair.B, optionsB, Validate, 8, deadline.Token);
        await Task.WhenAll(aTask, bTask);
        await using var a = await aTask;
        await using var b = await bTask;
        Assert.NotEqual(Guid.Empty, a.ConnectionId);
        Assert.Equal(a.ConnectionId, b.ConnectionId);
        using CancellationTokenSource cancelled = new(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a.SendAsync(new byte[] { 1 }, cancelled.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => a.SendAsync(new byte[9], deadline.Token));
        await a.SendAsync(new byte[] { 3, 4 }, deadline.Token);
        Assert.Equal(new byte[] { 3, 4 }, (await b.ReadAsync(deadline.Token)).ToArray());
        await b.SendAsync(new byte[12], deadline.Token);
        Assert.Equal(12, (await a.ReadAsync(deadline.Token)).Length);
        Task<ReadOnlyMemory<byte>> cancelledRead = b.ReadAsync(cancelled.Token).AsTask();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledRead);
        Task<ReadOnlyMemory<byte>> waiting = b.ReadAsync(deadline.Token).AsTask();
        await a.DisposeAsync();
        Assert.NotNull(await Record.ExceptionAsync(() => waiting.WaitAsync(deadline.Token)));
        Assert.False(pair.A.CanRead);
    }

    [Fact]
    public async Task Reconnection_with_same_session_identity_has_fresh_shared_connection_id()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        Guid sessionId = Guid.NewGuid();
        Guid? previous = null;
        for (int i = 0; i < 2; i++)
        {
            await using var pair = await Pair.CreateAsync(deadline.Token);
            ValueTask<bool> Validate(PeerTransferSessionHello _, ReadOnlyMemory<byte> certificate, CancellationToken token) =>
                ValueTask.FromResult(certificate.Span.SequenceEqual(pair.Certificate.RawData));
            var aTask = ExperimentalPeerControlSession.ConnectAsync(pair.A, Options(sessionId, "a", "b"), Validate, cancellationToken: deadline.Token);
            var bTask = ExperimentalPeerControlSession.AcceptAsync(pair.B, Options(sessionId, "b", "a"), Validate, cancellationToken: deadline.Token);
            await Task.WhenAll(aTask, bTask);
            await using var a = await aTask;
            await using var b = await bTask;
            Assert.NotEqual(Guid.Empty, a.ConnectionId);
            Assert.Equal(a.ConnectionId, b.ConnectionId);
            if (previous.HasValue) Assert.NotEqual(previous.Value, a.ConnectionId);
            previous = a.ConnectionId;
        }
    }

    [Fact]
    public async Task Concurrent_bidirectional_control_producers_preserve_all_messages()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var aTask = ExperimentalPeerControlSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        var bTask = ExperimentalPeerControlSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        await Task.WhenAll(aTask, bTask);
        await using var a = await aTask;
        await using var b = await bTask;
        for (int batch = 0; batch < 20; batch++)
        {
            Task[] writes = Enumerable.Range(0, 4).Select(i => a.SendAsync(new byte[] { (byte)i }, deadline.Token))
                .Concat(Enumerable.Range(0, 4).Select(i => b.SendAsync(new byte[] { (byte)(i + 10) }, deadline.Token))).ToArray();
            await Task.WhenAll(writes).WaitAsync(deadline.Token);
            var readA = new HashSet<byte>(); var readB = new HashSet<byte>();
            for (int i = 0; i < 4; i++)
            {
                readA.Add((await a.ReadAsync(deadline.Token)).Span[0]);
                readB.Add((await b.ReadAsync(deadline.Token)).Span[0]);
            }
            Assert.Equal(new byte[] { 10, 11, 12, 13 }, readA.Order());
            Assert.Equal(new byte[] { 0, 1, 2, 3 }, readB.Order());
        }
    }

    [Fact]
    public async Task Wrong_certificate_authorization_fails_both_sides()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var a = ExperimentalPeerControlSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(false), cancellationToken: deadline.Token);
        var b = ExperimentalPeerControlSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(a, b).WaitAsync(deadline.Token));
        Assert.IsType<UnauthorizedAccessException>(await Record.ExceptionAsync(() => a));
        Assert.False(b.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Public_client_rejects_v1_frame_without_fallback()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var connecting = ExperimentalPeerControlSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        var hello = await PeerTransferV2Wire.ReadAsync(pair.B, 8192, deadline.Token);
        Assert.Equal(PeerTransferV2FrameKind.Hello, hello.Kind);
        using MemoryStream buffer = new();
        await PeerTransferV2Wire.WriteAsync(buffer, new(PeerTransferV2FrameKind.HelloReply, default, hello.Payload), 8192, deadline.Token);
        byte[] frame = buffer.ToArray(); frame[4] = 1;
        await pair.B.WriteAsync(frame, deadline.Token);
        Assert.IsType<InvalidDataException>(await Record.ExceptionAsync(() => connecting.WaitAsync(deadline.Token)));
        Assert.False(pair.A.CanRead);
    }

    [Fact]
    public async Task Invalid_tls_precondition_leaves_stream_with_caller()
    {
        using MemoryStream underlying = new();
        using SslStream tls = new(underlying, leaveInnerStreamOpen: true);
        await Assert.ThrowsAsync<ArgumentException>(() => ExperimentalPeerControlSession.ConnectAsync(tls, Options(Guid.NewGuid(), "a", "b"), (_, _, _) => ValueTask.FromResult(true)));
        Assert.True(underlying.CanRead);
    }

    [Fact]
    public async Task Public_transfer_512k_is_bounded_verified_and_sequential()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var aTask = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.Certificate.RawData)), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bTask = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.Certificate.RawData)), (metadata, length, _) => ValueTask.FromResult(metadata.Span.SequenceEqual(new byte[] { 7 }) && length == 512 * 1024), deadline.Token);
        await Task.WhenAll(aTask, bTask);
        await using var a = await aTask;
        await using var b = await bTask;
        byte[] data = RandomNumberGenerator.GetBytes(512 * 1024);
        var sender = await a.OpenAsync(new byte[] { 7 }, data.Length, deadline.Token);
        var receiver = await b.AcceptTransferAsync(deadline.Token);
        Assert.Equal(new byte[] { 7 }, receiver.Metadata.ToArray());
        for (int i = 0; i < 4; i++) await sender.SendAsync(data.AsMemory(i * 16384, 16384), deadline.Token);
        using (CancellationTokenSource cancelled = new())
        {
            Task cancelledSend = sender.SendAsync(data.AsMemory(4 * 16384, 16384), cancelled.Token);
            Assert.False(cancelledSend.IsCompleted);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledSend);
        }
        Task stalled = sender.SendAsync(data.AsMemory(4 * 16384, 16384), deadline.Token);
        Assert.False(stalled.IsCompleted);
        using MemoryStream received = new();
        using (var first = (await receiver.ReadAsync(deadline.Token))!)
        {
            received.Write(first.Memory.Span);
            await Assert.ThrowsAsync<InvalidOperationException>(() => receiver.CompleteAsync(deadline.Token));
            Assert.False(stalled.IsCompleted);
        }
        await stalled.WaitAsync(deadline.Token);
        Task produce = Task.Run(async () =>
        {
            for (int i = 5; i < 32; i++) await sender.SendAsync(data.AsMemory(i * 16384, 16384), deadline.Token);
            await sender.FinishAsync(deadline.Token);
        });
        while (await receiver.ReadAsync(deadline.Token) is { } lease)
        {
            using (lease) received.Write(lease.Memory.Span);
        }
        await produce.WaitAsync(deadline.Token);
        Assert.Equal(SHA256.HashData(data), SHA256.HashData(received.ToArray()));
        await receiver.CompleteAsync(deadline.Token);
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await sender.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await receiver.WaitForOutcomeAsync(deadline.Token));
        await Assert.ThrowsAsync<IOException>(() => a.OpenAsync(new byte[] { 8 }, 0, deadline.Token));
        var reverse = await b.OpenAsync(ReadOnlyMemory<byte>.Empty, 0, deadline.Token);
        var reverseReceiver = await a.AcceptTransferAsync(deadline.Token);
        await reverse.FinishAsync(deadline.Token);
        Assert.Null(await reverseReceiver.ReadAsync(deadline.Token));
        await reverseReceiver.CompleteAsync(deadline.Token);
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await reverse.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await reverseReceiver.WaitForOutcomeAsync(deadline.Token));
    }

    [Fact]
    public async Task Public_transfer_failure_cancellation_rejection_and_reconnect()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        Guid sessionId = Guid.NewGuid(); Guid previous = Guid.Empty;
        for (int iteration = 0; iteration < 2; iteration++)
        {
            await using var pair = await Pair.CreateAsync(deadline.Token);
            int approvals = 0;
            var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(sessionId, "a", "b"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.Certificate.RawData)), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
            var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(sessionId, "b", "a"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.Certificate.RawData)), (_, _, _) => ValueTask.FromResult(Interlocked.Increment(ref approvals) > 1), deadline.Token);
            await Task.WhenAll(at, bt);
            await using var a = await at; await using var b = await bt;
            Assert.Equal(a.ConnectionId, b.ConnectionId); Assert.NotEqual(previous, a.ConnectionId); previous = a.ConnectionId;
            await Assert.ThrowsAsync<IOException>(() => a.OpenAsync(new byte[] { 1 }, 1, deadline.Token));
            var sender = await a.OpenAsync(new byte[] { 2 }, 1, deadline.Token);
            var receiver = await b.AcceptTransferAsync(deadline.Token);
            await sender.SendAsync(new byte[] { 1 }, deadline.Token);
            using (var lease = (await receiver.ReadAsync(deadline.Token))!) Assert.Equal(1, lease.Memory.Span[0]);
            await sender.FinishAsync(deadline.Token);
            Assert.Null(await receiver.ReadAsync(deadline.Token));
            receiver.Fail();
            Assert.Equal(ExperimentalPeerTransferOutcome.Failed, await sender.WaitForOutcomeAsync(deadline.Token));
            Assert.Equal(ExperimentalPeerTransferOutcome.Failed, await receiver.WaitForOutcomeAsync(deadline.Token));
            sender = await a.OpenAsync(new byte[] { 3 }, 1, deadline.Token);
            receiver = await b.AcceptTransferAsync(deadline.Token);
            sender.Cancel();
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await sender.WaitForOutcomeAsync(deadline.Token));
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await receiver.WaitForOutcomeAsync(deadline.Token));
        }
    }

    [Fact]
    public async Task Public_transfer_disconnect_wakes_blocked_writer_and_reader()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var sender = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 5, deadline.Token);
        var receiver = await b.AcceptTransferAsync(deadline.Token);
        for (int i = 0; i < 4; i++) await sender.SendAsync(new byte[] { 1 }, deadline.Token);
        Task blocked = sender.SendAsync(new byte[] { 1 }, deadline.Token);
        Assert.False(blocked.IsCompleted);
        await b.DisposeAsync();
        Assert.NotNull(await Record.ExceptionAsync(() => blocked.WaitAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => sender.WaitForOutcomeAsync(deadline.Token)));
        Assert.NotNull(await Record.ExceptionAsync(() => receiver.ReadAsync(deadline.Token).AsTask()));
    }

    [Fact]
    public async Task Public_transfer_rejects_excess_data_from_authenticated_peer()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var sender = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 1, deadline.Token);
        var receiver = await b.AcceptTransferAsync(deadline.Token);
        var id = new PeerTransferV2Id(a.ConnectionId, PeerTransferV2Origin.Initiator, 1);
        await PeerTransferV2Wire.WriteAsync(pair.A, new(PeerTransferV2FrameKind.Data, id, new byte[] { 1, 2 }), 8192, deadline.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => receiver.ReadAsync(deadline.Token).AsTask());
        Assert.Equal(ExperimentalPeerTransferOutcome.Failed, await sender.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(ExperimentalPeerTransferOutcome.Failed, await receiver.WaitForOutcomeAsync(deadline.Token));
    }

    [Fact]
    public async Task Trailing_frame_after_declared_length_is_rejected()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var sender = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 1, deadline.Token);
        var receiver = await b.AcceptTransferAsync(deadline.Token);
        await sender.SendAsync(new byte[] { 1 }, deadline.Token);
        using (var lease = (await receiver.ReadAsync(deadline.Token))!) Assert.Equal(1, lease.Memory.Span[0]);
        var id = new PeerTransferV2Id(a.ConnectionId, PeerTransferV2Origin.Initiator, 1);
        await PeerTransferV2Wire.WriteAsync(pair.A, new(PeerTransferV2FrameKind.Data, id, new byte[] { 2 }), 8192, deadline.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => receiver.ReadAsync(deadline.Token).AsTask());
        Assert.Equal(ExperimentalPeerTransferOutcome.Failed, await sender.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(ExperimentalPeerTransferOutcome.Failed, await receiver.WaitForOutcomeAsync(deadline.Token));
    }

    [Fact]
    public async Task Public_transfer_requires_certificate_binding()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(false), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(at, bt).WaitAsync(deadline.Token));
        Assert.IsType<UnauthorizedAccessException>(await Record.ExceptionAsync(() => at));
        Assert.False(bt.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Lease_disposal_racing_receiver_cancellation_does_not_break_session()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        for (int i = 0; i < 40; i++)
        {
            var sender = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 1, deadline.Token);
            var receiver = await b.AcceptTransferAsync(deadline.Token);
            await sender.SendAsync(new byte[] { 42 }, deadline.Token);
            var lease = (await receiver.ReadAsync(deadline.Token))!;
            await Task.WhenAll(Task.Run(receiver.Cancel), Task.Run(lease.Dispose)).WaitAsync(deadline.Token);
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await sender.WaitForOutcomeAsync(deadline.Token));
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await receiver.WaitForOutcomeAsync(deadline.Token));
            lease.Dispose();
        }
        await a.SendControlAsync(new byte[] { 1 }, deadline.Token);
        Assert.Equal(1, (await b.ReadControlAsync(deadline.Token)).Span[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sender_end_interrupts_credit_blocked_send_and_leaves_session_usable(bool fail)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var sender = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 5, deadline.Token);
        var receiver = await b.AcceptTransferAsync(deadline.Token);
        for (int i = 0; i < 4; i++) await sender.SendAsync(new byte[] { 1 }, deadline.Token);
        Task blocked = sender.SendAsync(new byte[] { 2 }, deadline.Token);
        Assert.False(blocked.IsCompleted);
        if (fail) sender.Fail(); else sender.Cancel();
        var expected = fail ? ExperimentalPeerTransferOutcome.Failed : ExperimentalPeerTransferOutcome.Cancelled;
        Assert.Equal(expected, await sender.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(expected, await receiver.WaitForOutcomeAsync(deadline.Token));
        Assert.NotNull(await Record.ExceptionAsync(() => blocked.WaitAsync(deadline.Token)));
        await a.SendControlAsync(new byte[] { 1 }, deadline.Token);
        Assert.Equal(1, (await b.ReadControlAsync(deadline.Token)).Span[0]);
    }

    [Fact]
    public async Task Competing_sender_end_requests_have_one_winner()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        for (int i = 0; i < 30; i++)
        {
            var sender = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 0, deadline.Token);
            var receiver = await b.AcceptTransferAsync(deadline.Token);
            Task cancel = Task.Run(sender.Cancel);
            Task fail = Task.Run(sender.Fail);
            Exception? cancelError = await Record.ExceptionAsync(() => cancel.WaitAsync(deadline.Token));
            Exception? failError = await Record.ExceptionAsync(() => fail.WaitAsync(deadline.Token));
            Assert.True((cancelError is null && failError is InvalidOperationException) || (failError is null && cancelError is InvalidOperationException));
            var expected = cancelError is null ? ExperimentalPeerTransferOutcome.Cancelled : ExperimentalPeerTransferOutcome.Failed;
            Assert.Equal(expected, await sender.WaitForOutcomeAsync(deadline.Token));
            Assert.Equal(expected, await receiver.WaitForOutcomeAsync(deadline.Token));
        }
    }

    [Fact]
    public async Task Sender_send_racing_cancel_preserves_terminal_order()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        for (int i = 0; i < 40; i++)
        {
            var sender = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 1, deadline.Token);
            var receiver = await b.AcceptTransferAsync(deadline.Token);
            Task send = Task.Run(() => sender.SendAsync(new byte[] { 1 }, deadline.Token));
            Task cancel = Task.Run(sender.Cancel);
            await cancel.WaitAsync(deadline.Token);
            Exception? error = await Record.ExceptionAsync(() => send.WaitAsync(deadline.Token));
            Assert.True(error is null or InvalidOperationException);
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await sender.WaitForOutcomeAsync(deadline.Token));
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await receiver.WaitForOutcomeAsync(deadline.Token));
        }
    }

    [Fact]
    public async Task Sender_finish_racing_cancel_never_fails_the_session()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        for (int i = 0; i < 50; i++)
        {
            var sender = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 0, deadline.Token);
            var receiver = await b.AcceptTransferAsync(deadline.Token);
            Task finish = Task.Run(() => sender.FinishAsync(deadline.Token));
            Task cancel = Task.Run(sender.Cancel);
            await cancel.WaitAsync(deadline.Token);
            Exception? finishError = await Record.ExceptionAsync(() => finish.WaitAsync(deadline.Token));
            Assert.True(finishError is null or InvalidOperationException);
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await sender.WaitForOutcomeAsync(deadline.Token));
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await receiver.WaitForOutcomeAsync(deadline.Token));
        }
    }

    [Fact]
    public async Task Retained_lease_across_retirement_remains_charged_to_receive_budget()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var sender = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 1, deadline.Token);
        var receiver = await b.AcceptTransferAsync(deadline.Token);
        await sender.SendAsync(new byte[] { 42 }, deadline.Token);
        var lease = (await receiver.ReadAsync(deadline.Token))!;
        receiver.Cancel();
        await sender.WaitForOutcomeAsync(deadline.Token);
        await receiver.WaitForOutcomeAsync(deadline.Token);
        Assert.Equal(42, lease.Memory.Span[0]);
        Assert.NotNull(await Record.ExceptionAsync(() => a.OpenAsync(ReadOnlyMemory<byte>.Empty, 1, deadline.Token)));
        lease.Dispose();
    }

    [Fact]
    public async Task Approval_receives_isolated_metadata_and_disposal_drains_callback()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pair = await Pair.CreateAsync(deadline.Token);
        int calls = 0;
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), async (metadata, _, token) =>
        {
            Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(metadata, out ArraySegment<byte> segment));
            segment.Array![segment.Offset] = 9;
            if (Interlocked.Increment(ref calls) == 1) return true;
            using var registration = token.Register(() => cancelled.TrySetResult(true));
            entered.TrySetResult(true);
            await release.Task;
            return true;
        }, deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        byte[] metadata = [1];
        var sender = await a.OpenAsync(metadata, 0, deadline.Token);
        metadata[0] = 2;
        var receiver = await b.AcceptTransferAsync(deadline.Token);
        var snapshot = receiver.Metadata;
        Assert.Equal(1, snapshot.Span[0]);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(snapshot, out ArraySegment<byte> snapshotArray));
        snapshotArray.Array![snapshotArray.Offset] = 8;
        Assert.Equal(1, receiver.Metadata.Span[0]);
        sender.Cancel();
        await sender.WaitForOutcomeAsync(deadline.Token);
        await receiver.WaitForOutcomeAsync(deadline.Token);
        var opening = a.OpenAsync(new byte[] { 1 }, 0, deadline.Token);
        await entered.Task.WaitAsync(deadline.Token);
        Task disposal = b.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(deadline.Token);
            Assert.False(disposal.IsCompleted);
        }
        finally { release.TrySetResult(true); }
        await disposal.WaitAsync(deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => opening.WaitAsync(deadline.Token)));
    }

    private static PeerTransferSessionOptions Options(Guid id, string local, string remote) =>
        new(id, local, remote, "fixture") { Authorizer = new Allow() };
    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken token) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client, server;
        internal X509Certificate2 Certificate { get; }
        internal SslStream A { get; }
        internal SslStream B { get; }
        internal Guid Id { get; } = Guid.NewGuid();
        private Pair(TcpListener listener, TcpClient client, TcpClient server, X509Certificate2 certificate, SslStream a, SslStream b)
        { this.listener = listener; this.client = client; this.server = server; Certificate = certificate; A = a; B = b; }
        internal static async Task<Pair> CreateAsync(CancellationToken token)
        {
            using RSA key = RSA.Create(2048);
            var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var client = new TcpClient(); await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            var server = await listener.AcceptTcpClientAsync(token);
            var a = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            var b = new SslStream(server.GetStream(), false, (_, _, _, _) => true);
            await Task.WhenAll(a.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { certificate } }, token), b.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, token));
            return new(listener, client, server, certificate, a, b);
        }
        public async ValueTask DisposeAsync() { await A.DisposeAsync(); await B.DisposeAsync(); client.Dispose(); server.Dispose(); listener.Stop(); Certificate.Dispose(); }
    }
}
