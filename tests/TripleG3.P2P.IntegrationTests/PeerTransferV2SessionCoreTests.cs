using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.IntegrationTests;

public sealed class PeerTransferV2SessionCoreTests
{
    [Fact]
    public async Task Negotiated_directional_control_limit_and_precancel_are_enforced()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token, bControlLimit: 2);
        await Assert.ThrowsAsync<ArgumentException>(() => pair.A.SendControlAsync(new byte[3], deadline.Token));
        using CancellationTokenSource cancelled = new(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pair.A.SendControlAsync(new byte[] { 9 }, cancelled.Token));
        await pair.A.SendControlAsync(new byte[] { 1, 2 }, deadline.Token);
        Assert.Equal(new byte[] { 1, 2 }, (await pair.B.ReadControlAsync(deadline.Token)).Payload.ToArray());
        await pair.B.SendControlAsync(new byte[] { 1, 2, 3 }, deadline.Token);
        Assert.Equal(new byte[] { 1, 2, 3 }, (await pair.A.ReadControlAsync(deadline.Token)).Payload.ToArray());
    }

    [Fact]
    public async Task Session_controls_flow_while_transfer_is_credit_stalled()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        await sender.SendAsync(new byte[] { 3 }, deadline.Token);
        using var lease = (await receiver.ReadAsync(deadline.Token))!;
        Task stalled = sender.SendAsync(new byte[] { 4 }, deadline.Token);
        Assert.False(stalled.IsCompleted);
        await pair.A.SendControlAsync(new byte[] { 10 }, deadline.Token);
        await pair.B.SendControlAsync(new byte[] { 20 }, deadline.Token);
        Assert.Equal(new byte[] { 10 }, (await pair.B.ReadControlAsync(deadline.Token)).Payload.ToArray());
        Assert.Equal(new byte[] { 20 }, (await pair.A.ReadControlAsync(deadline.Token)).Payload.ToArray());
        lease.Dispose(); receiver.ReturnCredit();
        await stalled.WaitAsync(deadline.Token);
        sender.Cancel();
        await sender.WaitRetiredAsync(deadline.Token);
        await receiver.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Controls_preserve_order_copy_payload_and_wake_on_disposal()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        for (int i = 0; i < 8; i++) await pair.A.SendControlAsync(new byte[] { (byte)i }, deadline.Token);
        for (int i = 0; i < 8; i++)
        {
            var message = await pair.B.ReadControlAsync(deadline.Token);
            byte[] copy = message.Payload.ToArray();
            Assert.Equal((byte)i, copy[0]);
            copy[0] = 255;
            Assert.Equal((byte)i, message.Payload.Span[0]);
        }
        using CancellationTokenSource cancelled = new();
        Task<PeerTransferV2SessionCore.ControlMessage> cancelledRead = pair.B.ReadControlAsync(cancelled.Token).AsTask();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledRead);
        Task<PeerTransferV2SessionCore.ControlMessage> pending = pair.B.ReadControlAsync(deadline.Token).AsTask();
        await pair.B.DisposeAsync();
        Assert.NotNull(await Record.ExceptionAsync(() => pending.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Control_queue_overflow_closes_connection_without_blocking_reader()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        for (int i = 0; i < 9; i++) await pair.A.SendControlAsync(new byte[] { (byte)i }, deadline.Token);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => receiver.WaitRetiredAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => sender.WaitRetiredAsync(deadline.Token)));
    }

    [Fact]
    public async Task Replayed_session_control_fails_closed()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        await pair.A.SendControlAsync(new byte[] { 5 }, deadline.Token);
        Assert.Equal(new byte[] { 5 }, (await pair.B.ReadControlAsync(deadline.Token)).Payload.ToArray());
        var replayId = new PeerTransferV2Id(sender.Id.Epoch, sender.Id.Origin, 1);
        await pair.SendRawAAsync(new(PeerTransferV2FrameKind.SessionControl, replayId, new byte[] { 5 }), deadline.Token);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => receiver.WaitRetiredAsync(deadline.Token)));
    }

    [Fact]
    public async Task Open_waits_for_explicit_approval_and_metadata_is_copied()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        var observed = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pair = await Pair.CreateAsync(deadline.Token, approve: (_, metadata, _) =>
        {
            observed.TrySetResult(metadata.ToArray());
            return new ValueTask<bool>(approval.Task);
        });
        byte[] payload = [1, 2, 3];
        Task<PeerTransferV2SessionCore.Transfer> open = pair.A.OpenAsync(payload, deadline.Token);
        byte[] seen = await observed.Task.WaitAsync(deadline.Token);
        payload[0] = 9;
        Assert.Equal(new byte[] { 1, 2, 3 }, seen);
        Assert.False(open.IsCompleted);
        approval.SetResult(true);
        var sender = await open.WaitAsync(deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        Assert.Equal(new byte[] { 1, 2, 3 }, receiver.Metadata.ToArray());
        sender.Cancel();
        await sender.WaitRetiredAsync(deadline.Token);
        await receiver.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Rejected_transfer_can_be_followed_by_an_approved_transfer()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        int count = 0;
        await using var pair = await Pair.CreateAsync(deadline.Token, approve: (_, _, _) => ValueTask.FromResult(Interlocked.Increment(ref count) > 1));
        await Assert.ThrowsAsync<IOException>(() => pair.A.OpenAsync(new byte[] { 1 }, deadline.Token));
        var accepted = await pair.A.OpenAsync(new byte[] { 2 }, deadline.Token);
        var inbound = await pair.B.AcceptAsync(deadline.Token);
        Assert.Equal(new byte[] { 2 }, inbound.Metadata.ToArray());
        accepted.Cancel();
        await accepted.WaitRetiredAsync(deadline.Token);
        await inbound.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Dispose_drains_uncooperative_approval_and_observes_late_failure()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pair = await Pair.CreateAsync(deadline.Token, approve: (_, _, token) =>
        {
            token.Register(() => cancelled.TrySetResult(true));
            observed.TrySetResult(true);
            return new ValueTask<bool>(approval.Task);
        });
        Task<PeerTransferV2SessionCore.Transfer> open = pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        await observed.Task.WaitAsync(deadline.Token);
        Task disposal = pair.B.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(deadline.Token);
            Assert.False(disposal.IsCompleted);
            Assert.IsType<IOException>(await Record.ExceptionAsync(() => open.WaitAsync(deadline.Token)));
        }
        finally { approval.TrySetException(new InvalidOperationException("Late host failure.")); }
        await disposal.WaitAsync(deadline.Token);
        Assert.True(approval.Task.IsFaulted);
    }

    [Fact]
    public async Task Approval_callback_failure_closes_the_session()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token, approve: (_, _, _) => ValueTask.FromException<bool>(new InvalidOperationException("Host denied by failure.")));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => pair.A.OpenAsync(new byte[] { 1 }, deadline.Token)));
    }

    [Fact]
    public async Task Data_sent_before_host_approval_fails_closed()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        var observed = new TaskCompletionSource<PeerTransferV2Id>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pair = await Pair.CreateAsync(deadline.Token, approve: (id, _, _) => { observed.TrySetResult(id); return new ValueTask<bool>(approval.Task); });
        Task<PeerTransferV2SessionCore.Transfer> open = pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var id = await observed.Task.WaitAsync(deadline.Token);
        await pair.SendRawAAsync(new(PeerTransferV2FrameKind.Data, id, new byte[] { 2 }), deadline.Token);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => open.WaitAsync(deadline.Token)));
        approval.TrySetResult(true);
    }

    [Fact]
    public async Task Duplicate_acceptance_fails_session_and_pending_transfer()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var incoming = await pair.B.AcceptAsync(deadline.Token);
        await pair.SendRawBAsync(new(PeerTransferV2FrameKind.OpenAccepted, outgoing.Id, ReadOnlyMemory<byte>.Empty), deadline.Token);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => outgoing.WaitRetiredAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => incoming.WaitRetiredAsync(deadline.Token)));
    }

    [Fact]
    public async Task Automated_sessions_complete_120_transfers_with_bounded_credit()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        for (int i = 0; i < 120; i++)
        {
            var outgoing = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
            var incoming = await pair.B.AcceptAsync(deadline.Token);
            await outgoing.SendAsync(new byte[] { (byte)i }, deadline.Token);
            using var first = (await incoming.ReadAsync(deadline.Token))!;
            Assert.Equal((byte)i, first.Memory.Span[0]);
            Task second = outgoing.SendAsync(new byte[] { 42 }, deadline.Token);
            Assert.False(second.IsCompleted);
            first.Dispose(); incoming.ReturnCredit();
            await second.WaitAsync(deadline.Token);
            using var last = (await incoming.ReadAsync(deadline.Token))!;
            Assert.Equal((byte)42, last.Memory.Span[0]);
            last.Dispose();
            outgoing.SenderComplete();
            await incoming.WaitSenderDoneAsync(deadline.Token);
            incoming.Complete();
            Assert.Equal(PeerTransferV2TerminalOutcome.Completed, await outgoing.WaitRetiredAsync(deadline.Token));
            Assert.Equal(PeerTransferV2TerminalOutcome.Completed, await incoming.WaitRetiredAsync(deadline.Token));
        }
    }

    [Fact]
    public async Task Next_open_waits_for_ack_write_completion_after_peer_receives_ack()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        var written = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextOpenRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int openCount = 0, approvalCount = 0;
        await using var pair = await Pair.CreateAsync(deadline.Token,
            approve: (_, _, _) => { Interlocked.Increment(ref approvalCount); return ValueTask.FromResult(true); },
            afterBFrameWrite: async (frame, token) =>
            {
                if (frame.Kind == PeerTransferV2FrameKind.FenceAcknowledgement && frame.Id.Sequence == 1)
                {
                    written.TrySetResult(true);
                    await release.Task.WaitAsync(token);
                }
            },
            onBOpenRead: () => { if (Interlocked.Increment(ref openCount) == 2) nextOpenRead.TrySetResult(true); });
        try
        {
            var first = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
            var firstReceiver = await pair.B.AcceptAsync(deadline.Token);
            first.Cancel();
            await written.Task.WaitAsync(deadline.Token);
            Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await first.WaitRetiredAsync(deadline.Token));
            Assert.False(firstReceiver.WaitRetiredAsync(deadline.Token).IsCompleted);
            var next = pair.A.OpenAsync(new byte[] { 2 }, deadline.Token);
            await nextOpenRead.Task.WaitAsync(deadline.Token);
            Assert.False(next.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref approvalCount));
            release.TrySetResult(true);
            var sender = await next.WaitAsync(deadline.Token);
            var receiver = await pair.B.AcceptAsync(deadline.Token);
            Assert.Equal(new byte[] { 2 }, receiver.Metadata.ToArray());
            sender.Cancel();
            Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await sender.WaitRetiredAsync(deadline.Token));
            Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await receiver.WaitRetiredAsync(deadline.Token));
            Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await firstReceiver.WaitRetiredAsync(deadline.Token));
        }
        finally { release.TrySetResult(true); }
    }

    [Fact]
    public async Task Cancellation_retires_and_session_remains_usable()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var incoming = await pair.B.AcceptAsync(deadline.Token);
        Task senderDone = incoming.WaitSenderDoneAsync(deadline.Token);
        await outgoing.SendAsync(new byte[] { 1 }, deadline.Token);
        outgoing.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => senderDone.WaitAsync(deadline.Token));
        Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await outgoing.WaitRetiredAsync(deadline.Token));
        Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await incoming.WaitRetiredAsync(deadline.Token));
        var next = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var nextIn = await pair.B.AcceptAsync(deadline.Token);
        next.Cancel();
        await next.WaitRetiredAsync(deadline.Token);
        await nextIn.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Cancel_before_accept_does_not_leave_a_stale_notification()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var cancelled = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        cancelled.Cancel();
        await cancelled.WaitRetiredAsync(deadline.Token);
        var next = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var accepted = await pair.B.AcceptAsync(deadline.Token);
        Assert.Equal(next.Id, accepted.Id);
        next.Cancel();
        await next.WaitRetiredAsync(deadline.Token);
        await accepted.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Simultaneous_opens_leave_no_stranded_open_waiters()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        using var start = new ManualResetEventSlim(false);
        Task<PeerTransferV2SessionCore.Transfer> first = Task.Run(async () => { start.Wait(deadline.Token); return await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token); });
        Task<PeerTransferV2SessionCore.Transfer> second = Task.Run(async () => { start.Wait(deadline.Token); return await pair.B.OpenAsync(new byte[] { 1 }, deadline.Token); });
        start.Set();
        await Record.ExceptionAsync(() => Task.WhenAll(first, second).WaitAsync(deadline.Token));
        Assert.True(first.IsCompleted);
        Assert.True(second.IsCompleted);
        if (first.IsCompletedSuccessfully)
        {
            var accepted = await pair.B.AcceptAsync(deadline.Token);
            (await first).Cancel();
            await (await first).WaitRetiredAsync(deadline.Token);
            await accepted.WaitRetiredAsync(deadline.Token);
        }
        if (second.IsCompletedSuccessfully)
        {
            var accepted = await pair.A.AcceptAsync(deadline.Token);
            (await second).Cancel();
            await (await second).WaitRetiredAsync(deadline.Token);
            await accepted.WaitRetiredAsync(deadline.Token);
        }
    }

    [Fact]
    public async Task Hostile_data_for_unknown_transfer_closes_session_and_wakes_accept()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        Task<PeerTransferV2SessionCore.Transfer> pending = pair.B.AcceptAsync(deadline.Token).AsTask();
        var unknown = new PeerTransferV2Id(Guid.NewGuid(), PeerTransferV2Origin.Initiator, 1);
        await pair.SendRawAAsync(new(PeerTransferV2FrameKind.Data, unknown, new byte[] { 1 }), deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => pending.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Credit_exhaustion_fails_closed_without_waiting_for_consumer()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var incoming = await pair.B.AcceptAsync(deadline.Token);
        await outgoing.SendAsync(new byte[] { 1 }, deadline.Token);
        await pair.SendRawAAsync(new(PeerTransferV2FrameKind.Data, outgoing.Id, new byte[] { 2 }), deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => incoming.WaitRetiredAsync(deadline.Token)));
        Assert.NotNull(await Record.ExceptionAsync(() => outgoing.WaitRetiredAsync(deadline.Token)));
    }

    [Fact]
    public async Task Oversized_data_is_rejected_even_below_wire_control_limit()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var incoming = await pair.B.AcceptAsync(deadline.Token);
        await pair.SendRawAAsync(new(PeerTransferV2FrameKind.Data, outgoing.Id, new byte[33]), deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => incoming.WaitRetiredAsync(deadline.Token)));
        Assert.NotNull(await Record.ExceptionAsync(() => outgoing.WaitRetiredAsync(deadline.Token)));
    }

    [Fact]
    public async Task Receiver_cancellation_wakes_blocked_sender_and_retires()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var incoming = await pair.B.AcceptAsync(deadline.Token);
        await outgoing.SendAsync(new byte[] { 1 }, deadline.Token);
        Task blocked = outgoing.SendAsync(new byte[] { 2 }, deadline.Token);
        Assert.False(blocked.IsCompleted);
        incoming.Cancel();
        Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await outgoing.WaitRetiredAsync(deadline.Token));
        Assert.Equal(PeerTransferV2TerminalOutcome.Cancelled, await incoming.WaitRetiredAsync(deadline.Token));
        Assert.NotNull(await Record.ExceptionAsync(() => blocked.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Completed_sender_still_allows_credit_return_and_end_of_input()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        await sender.SendAsync(new byte[] { 3 }, deadline.Token);
        sender.SenderComplete();
        await receiver.WaitSenderDoneAsync(deadline.Token);
        using var lease = (await receiver.ReadAsync(deadline.Token))!;
        lease.Dispose();
        receiver.ReturnCredit();
        Assert.Null(await receiver.ReadAsync(deadline.Token));
        receiver.Complete();
        Assert.Equal(PeerTransferV2TerminalOutcome.Completed, await sender.WaitRetiredAsync(deadline.Token));
        await receiver.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Retained_consumer_lease_prevents_unbounded_reuse_of_budget()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        await sender.SendAsync(new byte[] { 7 }, deadline.Token);
        var retained = (await receiver.ReadAsync(deadline.Token))!;
        sender.SenderComplete();
        await receiver.WaitSenderDoneAsync(deadline.Token);
        receiver.Complete();
        await sender.WaitRetiredAsync(deadline.Token);
        await receiver.WaitRetiredAsync(deadline.Token);
        Assert.Equal((byte)7, retained.Memory.Span[0]);
        var second = pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => second.WaitAsync(deadline.Token)));
        retained.Dispose();
        var third = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var thirdReceiver = await pair.B.AcceptAsync(deadline.Token);
        third.Cancel();
        await third.WaitRetiredAsync(deadline.Token);
        await thirdReceiver.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Late_replayed_frame_closes_session()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        sender.Cancel();
        await sender.WaitRetiredAsync(deadline.Token);
        await receiver.WaitRetiredAsync(deadline.Token);
        Task<PeerTransferV2SessionCore.Transfer> pending = pair.B.AcceptAsync(deadline.Token).AsTask();
        await pair.SendRawAAsync(new(PeerTransferV2FrameKind.Open, sender.Id, ReadOnlyMemory<byte>.Empty), deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => pending.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Disconnect_mid_header_wakes_pending_receiver()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        Task<PeerTransferV2SessionCore.Transfer> pending = pair.B.AcceptAsync(deadline.Token).AsTask();
        await pair.SendPartialAndDisconnectAsync(deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => pending.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Disconnect_mid_payload_fails_transfer_and_unblocks_readers()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        Task<PeerTransferV2CreditReceiveQueue.Lease?> pending = receiver.ReadAsync(deadline.Token).AsTask();
        await pair.SendPartialPayloadAndDisconnectAsync(sender.Id, deadline.Token);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => receiver.WaitRetiredAsync(deadline.Token)));
        Assert.NotNull(await Record.ExceptionAsync(() => pending.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Many_concurrent_producers_preserve_each_frame_and_session_capacity()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        Task[] writes = Enumerable.Range(0, 32).Select(i => sender.SendAsync(new byte[] { (byte)i }, deadline.Token)).ToArray();
        HashSet<byte> received = [];
        for (int i = 0; i < writes.Length; i++)
        {
            using var lease = (await receiver.ReadAsync(deadline.Token))!;
            Assert.True(received.Add(lease.Memory.Span[0]));
            lease.Dispose();
            receiver.ReturnCredit();
        }
        await Task.WhenAll(writes).WaitAsync(deadline.Token);
        sender.SenderComplete();
        await receiver.WaitSenderDoneAsync(deadline.Token);
        receiver.Complete();
        await sender.WaitRetiredAsync(deadline.Token);
        await receiver.WaitRetiredAsync(deadline.Token);
        Assert.Equal(32, received.Count);
    }

    [Fact]
    public async Task Cancelled_accept_wait_and_concurrent_disposal_complete_promptly()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        using CancellationTokenSource cancel = new();
        Task<PeerTransferV2SessionCore.Transfer> cancelled = pair.B.AcceptAsync(cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Task<PeerTransferV2SessionCore.Transfer> waiting = pair.B.AcceptAsync(deadline.Token).AsTask();
        await Task.WhenAll(pair.B.DisposeAsync().AsTask(), pair.B.DisposeAsync().AsTask()).WaitAsync(deadline.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => waiting.WaitAsync(deadline.Token)));
    }

    [Fact]
    public async Task Concurrent_send_and_completion_rejects_late_send_without_killing_session()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        await sender.SendAsync(new byte[] { 1 }, deadline.Token);
        Task blocked = sender.SendAsync(new byte[] { 2 }, deadline.Token);
        Assert.False(blocked.IsCompleted);
        sender.SenderComplete();
        await receiver.WaitSenderDoneAsync(deadline.Token);
        using var lease = (await receiver.ReadAsync(deadline.Token))!;
        lease.Dispose(); receiver.ReturnCredit();
        Assert.NotNull(await Record.ExceptionAsync(() => blocked.WaitAsync(deadline.Token)));
        receiver.Complete();
        Assert.Equal(PeerTransferV2TerminalOutcome.Completed, await sender.WaitRetiredAsync(deadline.Token));
        await receiver.WaitRetiredAsync(deadline.Token);
    }

    [Fact]
    public async Task Concurrent_send_and_cancellation_complete_without_hanging()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        for (int i = 0; i < 20; i++)
        {
            var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
            var receiver = await pair.B.AcceptAsync(deadline.Token);
            Task send = Task.Run(() => sender.SendAsync(new byte[] { 1 }, deadline.Token));
            Task cancel = Task.Run(receiver.Cancel);
            await Task.WhenAll(cancel, sender.WaitRetiredAsync(deadline.Token), receiver.WaitRetiredAsync(deadline.Token)).WaitAsync(deadline.Token);
            await Record.ExceptionAsync(() => send.WaitAsync(deadline.Token));
        }
    }

    [Fact]
    public async Task Repeated_shutdown_wakes_multiple_cancelled_and_live_producers()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
        for (int iteration = 0; iteration < 5; iteration++)
        {
            await using var pair = await Pair.CreateAsync(deadline.Token);
            var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
            await pair.B.AcceptAsync(deadline.Token);
            await sender.SendAsync(new byte[] { 1 }, deadline.Token);
            using CancellationTokenSource cancel = new();
            Task[] cancelled = Enumerable.Range(0, 8).Select(_ => sender.SendAsync(new byte[] { 2 }, cancel.Token)).ToArray();
            Task[] pending = Enumerable.Range(0, 8).Select(_ => sender.SendAsync(new byte[] { 3 }, deadline.Token)).ToArray();
            cancel.Cancel();
            await Task.WhenAll(pair.B.DisposeAsync().AsTask(), pair.B.DisposeAsync().AsTask()).WaitAsync(deadline.Token);
            foreach (Task task in cancelled.Concat(pending))
                Assert.NotNull(await Record.ExceptionAsync(() => task.WaitAsync(deadline.Token)));
        }
    }

    [Fact]
    public async Task Teardown_wakes_sender_waiting_for_credit()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token);
        var outgoing = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        await pair.B.AcceptAsync(deadline.Token);
        await outgoing.SendAsync(new byte[] { 1 }, deadline.Token);
        Task blocked = outgoing.SendAsync(new byte[] { 2 }, deadline.Token);
        Assert.False(blocked.IsCompleted);
        await pair.B.DisposeAsync();
        Assert.NotNull(await Record.ExceptionAsync(() => blocked.WaitAsync(deadline.Token)));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    public async Task Partial_tls_record_write_closes_both_sessions_and_pending_operations(int failAfter)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        await using var pair = await Pair.CreateAsync(deadline.Token, injectFault: true);
        var sender = await pair.A.OpenAsync(new byte[] { 1 }, deadline.Token);
        var receiver = await pair.B.AcceptAsync(deadline.Token);
        Task<PeerTransferV2CreditReceiveQueue.Lease?> read = receiver.ReadAsync(deadline.Token).AsTask();
        pair.ArmWriteFault(failAfter);
        Task sending = sender.SendAsync(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, deadline.Token);
        await pair.WaitForPartialWriteAsync(deadline.Token);
        Task waiting = sender.SendAsync(new byte[] { 9 }, deadline.Token);
        Assert.False(waiting.IsCompleted);
        pair.TriggerDisconnect();
        Assert.NotNull(await Record.ExceptionAsync(() => sending.WaitAsync(deadline.Token)));
        Assert.NotNull(await Record.ExceptionAsync(() => waiting.WaitAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => sender.WaitRetiredAsync(deadline.Token)));
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => receiver.WaitRetiredAsync(deadline.Token)));
        Assert.NotNull(await Record.ExceptionAsync(() => read.WaitAsync(deadline.Token)));
        Assert.Equal(failAfter, pair.BytesBeforeFault);
    }

    [Theory]
    [InlineData((int)PeerTransferV2FrameKind.Cancel)]
    [InlineData((int)PeerTransferV2FrameKind.Failed)]
    public async Task Preaccept_terminal_from_hostile_tls_peer_fails_pending_open(int kind)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var client = new TcpClient(); await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using var server = await listener.AcceptTcpClientAsync(deadline.Token);
        await using var a = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await using var b = new SslStream(server.GetStream(), false, (_, _, _, _) => true);
        await Task.WhenAll(a.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { cert } }, deadline.Token), b.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert, ClientCertificateRequired = true }, deadline.Token));
        Guid session = Guid.NewGuid();
        PeerTransferV2NegotiationOptions Options(string local, string remote) => new(new PeerTransferSessionOptions(session, local, remote, "grant") { Authorizer = new Allow(), MaximumConcurrentTransfers = 1 }, 1, 1, 32, 32)
        { CertificateAuthorizer = (hello, certificate, _) => ValueTask.FromResult(hello.SenderDeviceId == remote && certificate.Span.SequenceEqual(cert.RawData)) };
        var creating = PeerTransferV2SessionCore.CreateAsync(a, Options("a", "b"), true, (_, _, _) => ValueTask.FromResult(true), deadline.Token);
        var accepting = PeerTransferV2Negotiation.NegotiateAsync(b, Options("b", "a"), false, deadline.Token);
        await Task.WhenAll(creating, accepting);
        await using var core = await creating;
        Task<PeerTransferV2SessionCore.Transfer> pending = core.OpenAsync(new byte[] { 1 }, deadline.Token);
        var open = await PeerTransferV2Wire.ReadAsync(b, 8192, deadline.Token);
        Assert.Equal(PeerTransferV2FrameKind.Open, open.Kind);
        await PeerTransferV2Wire.WriteAsync(b, new((PeerTransferV2FrameKind)kind, open.Id, ReadOnlyMemory<byte>.Empty), 8192, deadline.Token);
        Assert.IsType<IOException>(await Record.ExceptionAsync(() => pending.WaitAsync(deadline.Token)));
        Assert.False(deadline.IsCancellationRequested);
    }

    private sealed class Allow : IPeerTransferSessionAuthorizer
    {
        public ValueTask<PeerTransferSessionAuthorization> AuthorizeAsync(PeerTransferSessionHello hello, CancellationToken cancellationToken) => ValueTask.FromResult(PeerTransferSessionAuthorization.Allow());
    }

    private sealed class FaultingNetworkStream(TcpClient client) : Stream
    {
        private readonly NetworkStream inner = client.GetStream();
        private readonly TaskCompletionSource<bool> trigger = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int remaining = -1;
        internal TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int BytesBeforeFault { get; private set; }
        internal void Arm(int count) => Volatile.Write(ref remaining, count);
        internal void Trigger() => trigger.TrySetResult(true);
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int limit = Volatile.Read(ref remaining);
            if (limit < 0) { await inner.WriteAsync(buffer, cancellationToken); return; }
            int count = Math.Min(limit, buffer.Length);
            if (count != 0)
            {
                await inner.WriteAsync(buffer[..count], cancellationToken);
                BytesBeforeFault += count;
                Volatile.Write(ref remaining, limit - count);
            }
            if (count < buffer.Length || limit == count)
            {
                Entered.TrySetResult(true);
                await trigger.Task.WaitAsync(cancellationToken);
                client.Client.LingerState = new LingerOption(true, 0);
                client.Client.Dispose();
                throw new IOException("Injected partial TLS transport write.");
            }
        }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        protected override void Dispose(bool disposing) { if (disposing) { trigger.TrySetResult(true); inner.Dispose(); } base.Dispose(disposing); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client, server;
        private readonly X509Certificate2 cert;
        private readonly SslStream aStream, bStream;
        private readonly FaultingNetworkStream? fault;
        internal PeerTransferV2SessionCore A { get; }
        internal PeerTransferV2SessionCore B { get; }
        private Pair(TcpListener listener, TcpClient client, TcpClient server, X509Certificate2 cert, SslStream aStream, SslStream bStream, FaultingNetworkStream? fault, PeerTransferV2SessionCore a, PeerTransferV2SessionCore b)
        { this.listener = listener; this.client = client; this.server = server; this.cert = cert; this.aStream = aStream; this.bStream = bStream; this.fault = fault; A = a; B = b; }
        internal static async Task<Pair> CreateAsync(CancellationToken token, bool injectFault = false, Func<PeerTransferV2Id, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>>? approve = null, int bControlLimit = 4096,
            Func<PeerTransferV2Frame, CancellationToken, ValueTask>? afterBFrameWrite = null, Action? onBOpenRead = null)
        {
            using RSA key = RSA.Create(2048);
            var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var client = new TcpClient(); await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            var server = await listener.AcceptTcpClientAsync(token);
            var fault = injectFault ? new FaultingNetworkStream(client) : null;
            var a = new SslStream(fault ?? (Stream)client.GetStream(), false, (_, _, _, _) => true);
            var b = new SslStream(server.GetStream(), false, (_, _, _, _) => true);
            await Task.WhenAll(a.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "fixture", ClientCertificates = new X509CertificateCollection { cert } }, token), b.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert, ClientCertificateRequired = true }, token));
            Guid id = Guid.NewGuid();
            PeerTransferV2NegotiationOptions Options(string local, string remote) => new(new PeerTransferSessionOptions(id, local, remote, "grant") { Authorizer = new Allow(), MaximumConcurrentTransfers = 1 }, 1, 1, 32, 32)
            { CertificateAuthorizer = (hello, actualCertificate, _) => ValueTask.FromResult(hello.SenderDeviceId == remote && actualCertificate.Span.SequenceEqual(cert.RawData)) };
            var at = PeerTransferV2SessionCore.CreateAsync(a, Options("a", "b"), true, (_, _, _) => ValueTask.FromResult(true), token);
            var bt = PeerTransferV2SessionCore.CreateAsync(b, Options("b", "a") with { ReceiveControlBytes = bControlLimit, AfterFrameWrite = afterBFrameWrite, OpenReadObserver = onBOpenRead }, false, approve ?? ((_, _, _) => ValueTask.FromResult(true)), token);
            await Task.WhenAll(at, bt);
            return new(listener, client, server, cert, a, b, fault, await at, await bt);
        }
        internal void ArmWriteFault(int bytes) => fault!.Arm(bytes);
        internal Task WaitForPartialWriteAsync(CancellationToken token) => fault!.Entered.Task.WaitAsync(token);
        internal void TriggerDisconnect() => fault!.Trigger();
        internal int BytesBeforeFault => fault!.BytesBeforeFault;
        internal async Task SendRawAAsync(PeerTransferV2Frame frame, CancellationToken token) =>
            await PeerTransferV2Wire.WriteAsync(aStream, frame, 8192, token);
        internal async Task SendRawBAsync(PeerTransferV2Frame frame, CancellationToken token) =>
            await PeerTransferV2Wire.WriteAsync(bStream, frame, 8192, token);
        internal async Task SendPartialPayloadAndDisconnectAsync(PeerTransferV2Id id, CancellationToken token)
        {
            using MemoryStream buffer = new();
            await PeerTransferV2Wire.WriteAsync(buffer, new(PeerTransferV2FrameKind.Data, id, new byte[8]), 8192, token);
            byte[] frame = buffer.ToArray();
            await aStream.WriteAsync(frame.AsMemory(0, PeerTransferV2Wire.HeaderBytes + 3), token);
            client.Client.LingerState = new LingerOption(true, 0);
            client.Client.Dispose();
        }
        internal async Task SendPartialAndDisconnectAsync(CancellationToken token)
        {
            await aStream.WriteAsync(new byte[] { 0x32, 0x54, 0x47 }, token);
            client.Client.LingerState = new LingerOption(true, 0);
            client.Client.Dispose();
        }
        public async ValueTask DisposeAsync() { await A.DisposeAsync(); await B.DisposeAsync(); client.Dispose(); server.Dispose(); listener.Stop(); cert.Dispose(); }
    }
}
