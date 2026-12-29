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
    public async Task Simultaneous_public_opens_transfer_512k_in_both_directions_repeatedly()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(60));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        int approvals = 0;
        var bothApproving = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<bool> Approve(ReadOnlyMemory<byte> metadata, int length, CancellationToken token)
        {
            Assert.Single(metadata.ToArray());
            Assert.Equal(512 * 1024, length);
            if (Interlocked.Increment(ref approvals) % 2 == 0) bothApproving.TrySetResult(true);
            await bothApproving.Task.WaitAsync(token);
            return true;
        }
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), Approve, deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), Approve, deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        for (int round = 0; round < 4; round++)
        {
            bothApproving = new(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[] left = RandomNumberGenerator.GetBytes(512 * 1024);
            byte[] right = RandomNumberGenerator.GetBytes(512 * 1024);
            var leftOpen = a.OpenAsync(new byte[] { 1 }, left.Length, deadline.Token);
            var rightOpen = b.OpenAsync(new byte[] { 2 }, right.Length, deadline.Token);
            await bothApproving.Task.WaitAsync(deadline.Token);
            await Task.WhenAll(leftOpen, rightOpen).WaitAsync(deadline.Token);
            var leftSender = await leftOpen; var rightSender = await rightOpen;
            var leftReceiver = await a.AcceptTransferAsync(deadline.Token);
            var rightReceiver = await b.AcceptTransferAsync(deadline.Token);
            Assert.Equal(new byte[] { 2 }, leftReceiver.Metadata.ToArray());
            Assert.Equal(new byte[] { 1 }, rightReceiver.Metadata.ToArray());
            await Assert.ThrowsAsync<InvalidOperationException>(() => a.OpenAsync(new byte[] { 3 }, 0, deadline.Token));
            async Task Send(ExperimentalPeerTransferSender sender, byte[] data, int chunk)
            {
                for (int offset = 0; offset < data.Length; offset += chunk)
                    await sender.SendAsync(data.AsMemory(offset, Math.Min(chunk, data.Length - offset)), deadline.Token);
                await sender.FinishAsync(deadline.Token);
            }
            async Task Receive(ExperimentalPeerTransferReceiver receiver, byte[] expected)
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (await receiver.ReadAsync(deadline.Token) is { } lease)
                    using (lease) hash.AppendData(lease.Memory.Span);
                Assert.Equal(SHA256.HashData(expected), hash.GetHashAndReset());
                await receiver.CompleteAsync(deadline.Token);
            }
            await Task.WhenAll(Send(leftSender, left, a.MaximumSendChunkBytes), Send(rightSender, right, b.MaximumSendChunkBytes),
                Receive(leftReceiver, right), Receive(rightReceiver, left)).WaitAsync(deadline.Token);
            var outcomes = await Task.WhenAll(leftSender.WaitForOutcomeAsync(deadline.Token), rightSender.WaitForOutcomeAsync(deadline.Token),
                leftReceiver.WaitForOutcomeAsync(deadline.Token), rightReceiver.WaitForOutcomeAsync(deadline.Token));
            Assert.All(outcomes, outcome => Assert.Equal(ExperimentalPeerTransferOutcome.Completed, outcome));
        }
    }

    [Fact]
    public async Task Cancelling_one_direction_does_not_stop_credit_stalled_opposite_direction()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var ao = a.OpenAsync(new byte[] { 1 }, 5, deadline.Token);
        var bo = b.OpenAsync(new byte[] { 2 }, 5, deadline.Token);
        await Task.WhenAll(ao, bo);
        var ar = await a.AcceptTransferAsync(deadline.Token);
        var br = await b.AcceptTransferAsync(deadline.Token);
        var sender = await ao; var cancelled = await bo;
        for (int i = 0; i < 4; i++) await sender.SendAsync(new byte[] { (byte)i }, deadline.Token);
        Task stalled = sender.SendAsync(new byte[] { 4 }, deadline.Token);
        Assert.False(stalled.IsCompleted);
        cancelled.Cancel();
        Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await cancelled.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await ar.WaitForOutcomeAsync(deadline.Token));
        Assert.False(stalled.IsCompleted);
        for (int i = 0; i < 5; i++)
            using (var lease = (await br.ReadAsync(deadline.Token))!) Assert.Equal(i, lease.Memory.Span[0]);
        await stalled.WaitAsync(deadline.Token);
        await sender.FinishAsync(deadline.Token);
        Assert.Null(await br.ReadAsync(deadline.Token));
        await br.CompleteAsync(deadline.Token);
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await sender.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await br.WaitForOutcomeAsync(deadline.Token));
    }

    [Fact]
    public async Task Disposing_drains_both_concurrent_approval_callbacks()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        int enteredCount = 0, cancelledCount = 0;
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<bool> Approve(ReadOnlyMemory<byte> _, int __, CancellationToken token)
        {
            using var registration = token.Register(() => { if (Interlocked.Increment(ref cancelledCount) == 2) cancelled.TrySetResult(true); });
            if (Interlocked.Increment(ref enteredCount) == 2) entered.TrySetResult(true);
            await release.Task;
            return true;
        }
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), Approve, deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        Task<ExperimentalPeerTransferSender> first = a.OpenAsync(new byte[] { 1 }, 0, deadline.Token);
        Task<ExperimentalPeerTransferSender> second = a.OpenAsync(new byte[] { 2 }, 0, deadline.Token);
        await entered.Task.WaitAsync(deadline.Token);
        Task disposal = b.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(deadline.Token);
            Assert.False(disposal.IsCompleted);
            Assert.IsType<IOException>(await Record.ExceptionAsync(() => first.WaitAsync(deadline.Token)));
            Assert.IsType<IOException>(await Record.ExceptionAsync(() => second.WaitAsync(deadline.Token)));
        }
        finally { release.TrySetResult(true); }
        await disposal.WaitAsync(deadline.Token);
    }

    [Fact]
    public async Task Controls_and_opposite_transfer_progress_when_one_transfer_exhausts_credit()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var ao = a.OpenAsync(new byte[] { 1 }, 5, deadline.Token);
        var bo = b.OpenAsync(new byte[] { 2 }, 1, deadline.Token);
        await Task.WhenAll(ao, bo);
        var ar = await a.AcceptTransferAsync(deadline.Token);
        var br = await b.AcceptTransferAsync(deadline.Token);
        var blockedSender = await ao; var otherSender = await bo;
        for (int i = 0; i < 4; i++) await blockedSender.SendAsync(new byte[] { 1 }, deadline.Token);
        Task blocked = blockedSender.SendAsync(new byte[] { 1 }, deadline.Token);
        Assert.False(blocked.IsCompleted);
        await Task.WhenAll(a.SendControlAsync(new byte[] { 7 }, deadline.Token), b.SendControlAsync(new byte[] { 8 }, deadline.Token), otherSender.SendAsync(new byte[] { 9 }, deadline.Token));
        Assert.Equal(7, (await b.ReadControlAsync(deadline.Token)).Span[0]);
        Assert.Equal(8, (await a.ReadControlAsync(deadline.Token)).Span[0]);
        using (var received = (await ar.ReadAsync(deadline.Token))!) Assert.Equal(9, received.Memory.Span[0]);
        await otherSender.FinishAsync(deadline.Token);
        Assert.Null(await ar.ReadAsync(deadline.Token));
        await ar.CompleteAsync(deadline.Token);
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await otherSender.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await ar.WaitForOutcomeAsync(deadline.Token));
        Assert.False(blocked.IsCompleted);
        br.Cancel();
        Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await blockedSender.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await br.WaitForOutcomeAsync(deadline.Token));
        Assert.NotNull(await Record.ExceptionAsync(() => blocked.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Transfer_and_control_only_sessions_fail_negotiation_without_downgrade()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var transfer = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var control = ExperimentalPeerControlSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), cancellationToken: deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => Task.WhenAll(transfer, control).WaitAsync(deadline.Token)));
        Assert.False(transfer.IsCompletedSuccessfully);
        Assert.False(control.IsCompletedSuccessfully);
        Assert.False(deadline.IsCancellationRequested);
    }

    [Fact]
    public async Task Two_unaccepted_offers_are_bounded_and_cancelled_notification_does_not_hide_the_other()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var first = await a.OpenAsync(new byte[] { 1 }, 0, deadline.Token);
        var second = await a.OpenAsync(new byte[] { 2 }, 0, deadline.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.OpenAsync(new byte[] { 3 }, 0, deadline.Token));
        second.Cancel();
        Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await second.WaitForOutcomeAsync(deadline.Token));
        var accepted = await b.AcceptTransferAsync(deadline.Token);
        Assert.Equal(new byte[] { 1 }, accepted.Metadata.ToArray());
        await first.FinishAsync(deadline.Token);
        Assert.Null(await accepted.ReadAsync(deadline.Token));
        await accepted.CompleteAsync(deadline.Token);
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await first.WaitForOutcomeAsync(deadline.Token));
        Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await accepted.WaitForOutcomeAsync(deadline.Token));
        var third = await a.OpenAsync(new byte[] { 3 }, 0, deadline.Token);
        var thirdReceiver = await b.AcceptTransferAsync(deadline.Token);
        Assert.Equal(new byte[] { 3 }, thirdReceiver.Metadata.ToArray());
        third.Cancel();
        await third.WaitForOutcomeAsync(deadline.Token);
        await thirdReceiver.WaitForOutcomeAsync(deadline.Token);
    }

    [Fact]
    public async Task Competing_accept_waiters_do_not_lose_queued_offers_during_retirement()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        for (int i = 0; i < 30; i++)
        {
            var first = await a.OpenAsync(new byte[] { 1 }, 0, deadline.Token);
            var second = await a.OpenAsync(new byte[] { 2 }, 0, deadline.Token);
            using CancellationTokenSource cancelWaiters = new();
            var accept1 = b.AcceptTransferAsync(cancelWaiters.Token).AsTask();
            var accept2 = b.AcceptTransferAsync(cancelWaiters.Token).AsTask();
            second.Cancel();
            await second.WaitForOutcomeAsync(deadline.Token);
            var accepted = await Task.WhenAny(accept1, accept2).WaitAsync(deadline.Token);
            var receiver = await accepted;
            if (receiver.Metadata.Span[0] == 2)
            {
                accepted = accepted == accept1 ? accept2 : accept1;
                receiver = await accepted.WaitAsync(deadline.Token);
            }
            Assert.Equal(new byte[] { 1 }, receiver.Metadata.ToArray());
            first.Cancel();
            await first.WaitForOutcomeAsync(deadline.Token);
            await receiver.WaitForOutcomeAsync(deadline.Token);
            cancelWaiters.Cancel();
            await Record.ExceptionAsync(() => Task.WhenAll(accept1, accept2));
        }
    }

    [Fact]
    public async Task Out_of_order_retirement_keeps_the_sequence_window_bounded_until_gap_closes()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var first = await a.OpenAsync(new byte[] { 1 }, 0, deadline.Token);
        var firstReceiver = await b.AcceptTransferAsync(deadline.Token);
        var second = await a.OpenAsync(new byte[] { 2 }, 0, deadline.Token);
        var secondReceiver = await b.AcceptTransferAsync(deadline.Token);
        second.Cancel();
        await second.WaitForOutcomeAsync(deadline.Token);
        await secondReceiver.WaitForOutcomeAsync(deadline.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.OpenAsync(new byte[] { 3 }, 0, deadline.Token));
        first.Cancel();
        await first.WaitForOutcomeAsync(deadline.Token);
        await firstReceiver.WaitForOutcomeAsync(deadline.Token);
        var third = await a.OpenAsync(new byte[] { 3 }, 0, deadline.Token);
        var thirdReceiver = await b.AcceptTransferAsync(deadline.Token);
        third.Cancel();
        await third.WaitForOutcomeAsync(deadline.Token);
        await thirdReceiver.WaitForOutcomeAsync(deadline.Token);
    }

    [Fact]
    public async Task Hostile_out_of_order_open_fails_all_active_transfers()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var ao = a.OpenAsync(new byte[] { 1 }, 0, deadline.Token);
        var bo = b.OpenAsync(new byte[] { 2 }, 0, deadline.Token);
        await Task.WhenAll(ao, bo);
        var ar = await a.AcceptTransferAsync(deadline.Token);
        var br = await b.AcceptTransferAsync(deadline.Token);
        var skipped = new PeerTransferV2Id(a.ConnectionId, PeerTransferV2Origin.Initiator, 3);
        await PeerTransferV2Wire.WriteAsync(pair.A, new(PeerTransferV2FrameKind.Open, skipped, new byte[] { 1 }), 8192, deadline.Token);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => br.WaitForOutcomeAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => bo.Result.WaitForOutcomeAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => ao.Result.WaitForOutcomeAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => ar.WaitForOutcomeAsync(deadline.Token)));
    }

    [Fact]
    public async Task Replayed_frame_on_one_of_two_active_transfers_fails_both()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        var first = await a.OpenAsync(new byte[] { 1 }, 0, deadline.Token);
        var firstReceiver = await b.AcceptTransferAsync(deadline.Token);
        first.Cancel();
        await first.WaitForOutcomeAsync(deadline.Token);
        await firstReceiver.WaitForOutcomeAsync(deadline.Token);
        var second = await a.OpenAsync(new byte[] { 2 }, 0, deadline.Token);
        var opposite = await b.OpenAsync(new byte[] { 3 }, 0, deadline.Token);
        var secondReceiver = await b.AcceptTransferAsync(deadline.Token);
        var oppositeReceiver = await a.AcceptTransferAsync(deadline.Token);
        var replay = new PeerTransferV2Id(a.ConnectionId, PeerTransferV2Origin.Initiator, 1);
        await PeerTransferV2Wire.WriteAsync(pair.A, new(PeerTransferV2FrameKind.Data, replay, new byte[] { 1 }), 8192, deadline.Token);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => secondReceiver.WaitForOutcomeAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => opposite.WaitForOutcomeAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => second.WaitForOutcomeAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => oppositeReceiver.WaitForOutcomeAsync(deadline.Token)));
    }

    [Theory]
    [InlineData(512 * 1024)]
    [InlineData(2 * 1024 * 1024)]
    public async Task Public_transfer_is_bounded_verified_and_sequential(int length)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var aTask = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.Certificate.RawData)), (_, _, _) => ValueTask.FromResult(true), length, deadline.Token);
        var bTask = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, cert, _) => ValueTask.FromResult(cert.Span.SequenceEqual(pair.Certificate.RawData)), (metadata, size, _) => ValueTask.FromResult(metadata.Span.SequenceEqual(new byte[] { 7 }) && size == length), length, deadline.Token);
        await Task.WhenAll(aTask, bTask);
        await using var a = await aTask;
        await using var b = await bTask;
        Assert.Equal(length, a.MaximumNegotiatedTransferBytes);
        Assert.Equal(length, b.MaximumNegotiatedTransferBytes);
        byte[] data = RandomNumberGenerator.GetBytes(length);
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
            for (int i = 5; i < data.Length / 16384; i++) await sender.SendAsync(data.AsMemory(i * 16384, 16384), deadline.Token);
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

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    [InlineData(512 * 1024 + 1)]
    public async Task Mismatched_limits_use_minimum_and_reject_forged_offers_before_host_approval(int forgedLength)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        int approvals = 0;
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => { Interlocked.Increment(ref approvals); return ValueTask.FromResult(true); }, ExperimentalPeerTransferSession.HardMaximumTransferBytes, deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => { Interlocked.Increment(ref approvals); return ValueTask.FromResult(true); }, deadline.Token);
        await Task.WhenAll(at, bt);
        await using var a = await at; await using var b = await bt;
        Assert.Equal(ExperimentalPeerTransferSession.MaximumTransferBytes, a.MaximumNegotiatedTransferBytes);
        Assert.Equal(a.MaximumNegotiatedTransferBytes, b.MaximumNegotiatedTransferBytes);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.OpenAsync(ReadOnlyMemory<byte>.Empty, a.MaximumNegotiatedTransferBytes + 1, deadline.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => b.OpenAsync(ReadOnlyMemory<byte>.Empty, b.MaximumNegotiatedTransferBytes + 1, deadline.Token));
        byte[] forged = new byte[8];
        "TGB2"u8.CopyTo(forged);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(forged.AsSpan(4), forgedLength);
        var core = (PeerTransferV2SessionCore)typeof(ExperimentalPeerTransferSession)
            .GetField("core", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(a)!;
        await Assert.ThrowsAsync<IOException>(() => core.OpenAsync(forged, deadline.Token));
        Assert.Equal(0, Volatile.Read(ref approvals));
        var reverseCore = (PeerTransferV2SessionCore)typeof(ExperimentalPeerTransferSession)
            .GetField("core", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(b)!;
        await Assert.ThrowsAsync<IOException>(() => reverseCore.OpenAsync(forged, deadline.Token));
        Assert.Equal(0, Volatile.Read(ref approvals));
        var valid = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, a.MaximumNegotiatedTransferBytes, deadline.Token);
        var receiver = await b.AcceptTransferAsync(deadline.Token);
        Assert.Equal(a.MaximumNegotiatedTransferBytes, receiver.Length);
        Assert.Equal(1, Volatile.Read(ref approvals));
        valid.Cancel();
        await valid.WaitForOutcomeAsync(deadline.Token);
        await receiver.WaitForOutcomeAsync(deadline.Token);
    }

    [Fact]
    public async Task Older_concurrent_transfer_hello_is_rejected_without_fallback()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var accepting = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var legacyOptions = new PeerTransferV2NegotiationOptions(Options(pair.Id, "a", "b") with { MaximumConcurrentTransfers = 2 }, 2, 4, 16384, 131072)
        { ConcurrentTransfers = true, CertificateAuthorizer = (_, _, _) => ValueTask.FromResult(true) };
        var legacy = PeerTransferV2Negotiation.NegotiateAsync(pair.A, legacyOptions, true, deadline.Token);
        await Record.ExceptionAsync(() => Task.WhenAll(legacy, accepting).WaitAsync(deadline.Token));
        Assert.IsType<InvalidDataException>(await Record.ExceptionAsync(() => accepting));
        Assert.False(legacy.IsCompletedSuccessfully);
        Assert.False(deadline.IsCancellationRequested);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task Invalid_local_transfer_limit_leaves_tls_stream_with_caller(int limit)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), limit, deadline.Token));
        Assert.True(pair.A.CanRead);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task Invalid_peer_transfer_limit_fails_negotiation(int limit)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var accepting = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        using MemoryStream payload = new();
        using (BinaryWriter writer = new(payload, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(pair.Id.ToByteArray()); writer.Write(2); writer.Write(Guid.NewGuid().ToByteArray());
            writer.Write(2); writer.Write(2); writer.Write(4); writer.Write(16384); writer.Write((long)131072);
            writer.Write((uint)7); writer.Write(4096);
            foreach (string text in new[] { "a", "b", "fixture" })
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text);
                writer.Write((ushort)bytes.Length); writer.Write(bytes);
            }
            writer.Write(limit);
        }
        await PeerTransferV2Wire.WriteAsync(pair.A, new(PeerTransferV2FrameKind.Hello, default, payload.ToArray()), 8192, deadline.Token);
        Assert.IsType<InvalidDataException>(await Record.ExceptionAsync(() => accepting.WaitAsync(deadline.Token)));
        Assert.False(pair.B.CanRead);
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
        var at = ExperimentalPeerTransferSession.ConnectAsync(pair.A, Options(pair.Id, "a", "b"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), ExperimentalPeerTransferSession.HardMaximumTransferBytes, deadline.Token);
        var bt = ExperimentalPeerTransferSession.AcceptAsync(pair.B, Options(pair.Id, "b", "a"), (_, _, _) => ValueTask.FromResult(true), (_, _, _) => ValueTask.FromResult(true), ExperimentalPeerTransferSession.HardMaximumTransferBytes, deadline.Token);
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
        var second = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 1, deadline.Token);
        var secondReceiver = await b.AcceptTransferAsync(deadline.Token);
        try
        {
            Assert.IsType<IOException>(await Record.ExceptionAsync(() => a.OpenAsync(ReadOnlyMemory<byte>.Empty, 1, deadline.Token)));
            await second.SendAsync(new byte[] { 43 }, deadline.Token);
            using (var secondLease = (await secondReceiver.ReadAsync(deadline.Token))!) Assert.Equal(43, secondLease.Memory.Span[0]);
            await second.FinishAsync(deadline.Token);
            Assert.Null(await secondReceiver.ReadAsync(deadline.Token));
            await secondReceiver.CompleteAsync(deadline.Token);
            Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await second.WaitForOutcomeAsync(deadline.Token));
            Assert.Equal(ExperimentalPeerTransferOutcome.Completed, await secondReceiver.WaitForOutcomeAsync(deadline.Token));
            lease.Dispose();
            var third = await a.OpenAsync(ReadOnlyMemory<byte>.Empty, 0, deadline.Token);
            var thirdReceiver = await b.AcceptTransferAsync(deadline.Token);
            third.Cancel();
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await third.WaitForOutcomeAsync(deadline.Token));
            Assert.Equal(ExperimentalPeerTransferOutcome.Cancelled, await thirdReceiver.WaitForOutcomeAsync(deadline.Token));
        }
        finally { lease.Dispose(); }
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
