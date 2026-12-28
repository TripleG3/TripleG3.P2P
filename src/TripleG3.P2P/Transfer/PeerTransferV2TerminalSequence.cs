namespace TripleG3.P2P.Transfer;

internal enum PeerTransferV2TerminalOutcome { None, Completed, Cancelled, Failed }
internal enum PeerTransferV2FrameDisposition { Process, DiscardData }

// Experimental accepted-transfer protocol sequencing, not a session implementation. The origin
// is the payload sender; the receiver decides the single terminal outcome. Sender Cancel/Failed
// are requests, whereas receiver Cancel/Failed/TransferCompleted are authoritative outcomes.
// Each direction is ordered independently. The caller serializes outbound transitions with frame
// admission, calls inbound transitions in wire order, and closes the session on any exception or
// uncertain write. PeerTransferV2State still owns write-drain/fence accounting; credit and payload
// validation remain the caller's responsibility, including for data discarded after an outcome.
internal sealed class PeerTransferV2TerminalSequence(bool localIsSender)
{
    private readonly object gate = new();
    private bool senderCompleted;
    private bool senderStopped;
    private bool fence;
    private bool fenceAcknowledged;
    private bool failed;
    private PeerTransferV2TerminalOutcome outcome;

    internal PeerTransferV2TerminalOutcome Outcome { get { lock (gate) return outcome; } }

    // Apply before making an admitted outbound frame visible to the writer, or before inbound
    // dispatch. The session must serialize each Apply with outbound queue admission and close if
    // admission fails; transitions cannot be rolled back once visible to another thread.
    internal PeerTransferV2FrameDisposition Apply(PeerTransferV2FrameKind kind, bool outbound)
    {
        lock (gate)
        {
            if (failed) throw new InvalidDataException("The transfer sequencing has failed.");
            try { return ApplyCore(kind, outbound); }
            catch (InvalidDataException) { failed = true; throw; }
        }
    }

    private PeerTransferV2FrameDisposition ApplyCore(PeerTransferV2FrameKind kind, bool outbound)
    {
        bool senderFrame = outbound == localIsSender;
        if (fenceAcknowledged) throw Invalid();
        switch (kind)
        {
            case PeerTransferV2FrameKind.Data:
                if (!senderFrame || fence || senderCompleted || senderStopped || (localIsSender && outcome != PeerTransferV2TerminalOutcome.None)) throw Invalid();
                return outcome == PeerTransferV2TerminalOutcome.None ? PeerTransferV2FrameDisposition.Process : PeerTransferV2FrameDisposition.DiscardData;
            case PeerTransferV2FrameKind.Credit:
                if (senderFrame || outcome != PeerTransferV2TerminalOutcome.None || (!localIsSender && fence)) throw Invalid();
                return PeerTransferV2FrameDisposition.Process;
            case PeerTransferV2FrameKind.SenderCompleted:
                if (!senderFrame || fence || senderCompleted || senderStopped || (localIsSender && outcome != PeerTransferV2TerminalOutcome.None)) throw Invalid();
                senderCompleted = true;
                return PeerTransferV2FrameDisposition.Process;
            case PeerTransferV2FrameKind.TransferCompleted:
                if (senderFrame || fence || outcome != PeerTransferV2TerminalOutcome.None || !senderCompleted || (!localIsSender && senderStopped)) throw Invalid();
                outcome = PeerTransferV2TerminalOutcome.Completed;
                return PeerTransferV2FrameDisposition.Process;
            case PeerTransferV2FrameKind.Cancel:
            case PeerTransferV2FrameKind.Failed:
                if (fence) throw Invalid();
                if (senderFrame)
                {
                    // A request may cross the receiver's already-queued outcome in the other
                    // direction. It cannot change that outcome and may appear only once.
                    if (senderStopped || (localIsSender && outcome != PeerTransferV2TerminalOutcome.None)) throw Invalid();
                    senderStopped = true;
                }
                else
                {
                    if (outcome != PeerTransferV2TerminalOutcome.None) throw Invalid();
                    outcome = kind == PeerTransferV2FrameKind.Cancel ? PeerTransferV2TerminalOutcome.Cancelled : PeerTransferV2TerminalOutcome.Failed;
                }
                return PeerTransferV2FrameDisposition.Process;
            case PeerTransferV2FrameKind.Fence:
                if (!senderFrame || fence || outcome == PeerTransferV2TerminalOutcome.None) throw Invalid();
                fence = true;
                return PeerTransferV2FrameDisposition.Process;
            case PeerTransferV2FrameKind.FenceAcknowledgement:
                if (senderFrame || !fence) throw Invalid();
                fenceAcknowledged = true;
                return PeerTransferV2FrameDisposition.Process;
            default:
                throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("Invalid v2 transfer frame sequence.");
}
