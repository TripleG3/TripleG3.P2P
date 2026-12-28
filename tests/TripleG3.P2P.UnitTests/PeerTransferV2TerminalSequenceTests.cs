using TripleG3.P2P.Transfer;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class PeerTransferV2TerminalSequenceTests
{
    private static readonly PeerTransferV2FrameKind Data = PeerTransferV2FrameKind.Data;
    private static readonly PeerTransferV2FrameKind Credit = PeerTransferV2FrameKind.Credit;
    private static readonly PeerTransferV2FrameKind SenderDone = PeerTransferV2FrameKind.SenderCompleted;
    private static readonly PeerTransferV2FrameKind Done = PeerTransferV2FrameKind.TransferCompleted;
    private static readonly PeerTransferV2FrameKind Cancel = PeerTransferV2FrameKind.Cancel;
    private static readonly PeerTransferV2FrameKind Fence = PeerTransferV2FrameKind.Fence;
    private static readonly PeerTransferV2FrameKind Ack = PeerTransferV2FrameKind.FenceAcknowledgement;

    private static void Both(PeerTransferV2TerminalSequence sender, PeerTransferV2TerminalSequence receiver, PeerTransferV2FrameKind kind, bool fromSender)
    {
        sender.Apply(kind, fromSender);
        receiver.Apply(kind, !fromSender);
    }

    [Fact]
    public void Normal_completion_requires_sender_end_then_receiver_outcome_and_fence_ack()
    {
        var sender = new PeerTransferV2TerminalSequence(true);
        var receiver = new PeerTransferV2TerminalSequence(false);
        Both(sender, receiver, Data, true);
        Both(sender, receiver, Credit, false);
        Both(sender, receiver, SenderDone, true);
        Both(sender, receiver, Credit, false);
        Both(sender, receiver, Done, false);
        Assert.Equal(PeerTransferV2TerminalOutcome.Completed, sender.Outcome);
        Both(sender, receiver, Fence, true);
        Both(sender, receiver, Ack, false);
        Assert.Throws<InvalidDataException>(() => sender.Apply(Data, true));
        Assert.Throws<InvalidDataException>(() => receiver.Apply(Fence, false));
    }

    [Theory]
    [InlineData((int)PeerTransferV2FrameKind.Cancel, (int)PeerTransferV2TerminalOutcome.Cancelled)]
    [InlineData((int)PeerTransferV2FrameKind.Failed, (int)PeerTransferV2TerminalOutcome.Failed)]
    public void Receiver_outcome_allows_prior_sender_frames_to_cross_but_discards_data(int stopValue, int outcomeValue)
    {
        var stop = (PeerTransferV2FrameKind)stopValue;
        var outcome = (PeerTransferV2TerminalOutcome)outcomeValue;
        var sender = new PeerTransferV2TerminalSequence(true);
        var receiver = new PeerTransferV2TerminalSequence(false);
        Assert.Equal(PeerTransferV2FrameDisposition.Process, sender.Apply(Data, true));
        Assert.Equal(PeerTransferV2FrameDisposition.Process, sender.Apply(SenderDone, true));
        receiver.Apply(stop, true);
        Assert.Equal(PeerTransferV2FrameDisposition.DiscardData, receiver.Apply(Data, false));
        receiver.Apply(SenderDone, false);
        sender.Apply(stop, false);
        Both(sender, receiver, Fence, true);
        Both(sender, receiver, Ack, false);
        Assert.Equal(outcome, sender.Outcome);
        Assert.Equal(outcome, receiver.Outcome);
    }

    [Theory]
    [InlineData((int)PeerTransferV2FrameKind.Cancel, (int)PeerTransferV2FrameKind.Cancel)]
    [InlineData((int)PeerTransferV2FrameKind.Cancel, (int)PeerTransferV2FrameKind.Failed)]
    [InlineData((int)PeerTransferV2FrameKind.Failed, (int)PeerTransferV2FrameKind.Cancel)]
    [InlineData((int)PeerTransferV2FrameKind.Failed, (int)PeerTransferV2FrameKind.Failed)]
    public void Concurrent_sender_request_and_receiver_outcome_are_settled_by_receiver(int requestValue, int resultValue)
    {
        var sender = new PeerTransferV2TerminalSequence(true);
        var receiver = new PeerTransferV2TerminalSequence(false);
        var request = (PeerTransferV2FrameKind)requestValue;
        var result = (PeerTransferV2FrameKind)resultValue;
        sender.Apply(request, true);
        receiver.Apply(result, true);
        receiver.Apply(request, false);
        sender.Apply(result, false);
        Both(sender, receiver, Fence, true);
        Both(sender, receiver, Ack, false);
        Assert.Equal(sender.Outcome, receiver.Outcome);
        Assert.Equal(result == Cancel ? PeerTransferV2TerminalOutcome.Cancelled : PeerTransferV2TerminalOutcome.Failed, sender.Outcome);
    }

    [Fact]
    public void Completion_can_cross_a_cancel_request_already_sent_but_not_yet_received()
    {
        var sender = new PeerTransferV2TerminalSequence(true);
        var receiver = new PeerTransferV2TerminalSequence(false);
        Both(sender, receiver, SenderDone, true);
        sender.Apply(Cancel, true);
        receiver.Apply(Done, true);
        receiver.Apply(Cancel, false);
        sender.Apply(Done, false);
        Both(sender, receiver, Fence, true);
        Both(sender, receiver, Ack, false);
        Assert.Equal(PeerTransferV2TerminalOutcome.Completed, sender.Outcome);
    }

    [Fact]
    public void Receiver_cannot_complete_after_observing_a_cancel_request()
    {
        var receiver = new PeerTransferV2TerminalSequence(false);
        receiver.Apply(SenderDone, false);
        receiver.Apply(Cancel, false);
        Assert.Throws<InvalidDataException>(() => receiver.Apply(Done, true));
        Assert.Throws<InvalidDataException>(() => receiver.Apply(Cancel, true));
    }

    [Theory]
    [InlineData((int)PeerTransferV2FrameKind.Data)]
    [InlineData((int)PeerTransferV2FrameKind.SenderCompleted)]
    [InlineData((int)PeerTransferV2FrameKind.Cancel)]
    [InlineData((int)PeerTransferV2FrameKind.Failed)]
    public void Receiver_rejects_sender_frames_after_fence(int late)
    {
        var receiver = new PeerTransferV2TerminalSequence(false);
        receiver.Apply(Cancel, true);
        receiver.Apply(Fence, false);
        Assert.Throws<InvalidDataException>(() => receiver.Apply((PeerTransferV2FrameKind)late, false));
    }

    [Fact]
    public void Credit_can_cross_sender_stop_and_fence_but_not_receiver_outcome()
    {
        var sender = new PeerTransferV2TerminalSequence(true);
        var receiver = new PeerTransferV2TerminalSequence(false);
        sender.Apply(Cancel, true);
        receiver.Apply(Credit, true);
        receiver.Apply(Cancel, false);
        sender.Apply(Credit, false);
        receiver.Apply(Cancel, true);
        sender.Apply(Cancel, false);
        Both(sender, receiver, Fence, true);
        Both(sender, receiver, Ack, false);
        Assert.Throws<InvalidDataException>(() => sender.Apply(Credit, false));
    }

    [Fact]
    public void Cancel_and_complete_race_has_one_receiver_decided_outcome()
    {
        for (int i = 0; i < 200; i++)
        {
            var receiver = new PeerTransferV2TerminalSequence(false);
            receiver.Apply(SenderDone, false);
            Exception? requestError = null;
            Exception? completionError = null;
            Parallel.Invoke(
                () => requestError = Record.Exception(() => receiver.Apply(Cancel, false)),
                () => completionError = Record.Exception(() => receiver.Apply(Done, true)));
            if (receiver.Outcome == PeerTransferV2TerminalOutcome.Completed)
            {
                Assert.Null(requestError);
                Assert.Null(completionError);
            }
            else
            {
                Assert.Null(requestError);
                Assert.IsType<InvalidDataException>(completionError);
            }
        }
    }

    [Fact]
    public void Duplicate_and_wrong_direction_frames_fail_closed()
    {
        foreach (var kind in new[] { Data, Credit, SenderDone, Done, Fence, Ack, PeerTransferV2FrameKind.Open })
        {
            var sequence = new PeerTransferV2TerminalSequence(true);
            bool outbound = kind == Credit || kind == Done || kind == Ack;
            Assert.Throws<InvalidDataException>(() => sequence.Apply(kind, outbound));
            Assert.Throws<InvalidDataException>(() => sequence.Apply(Data, true));
        }
        var duplicate = new PeerTransferV2TerminalSequence(true);
        duplicate.Apply(SenderDone, true);
        Assert.Throws<InvalidDataException>(() => duplicate.Apply(SenderDone, true));
    }
}
