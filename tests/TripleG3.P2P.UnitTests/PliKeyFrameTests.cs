using TripleG3.P2P.Video;
using TripleG3.P2P.Video.Negotiation;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public class PliKeyFrameTests
{
    private sealed class FakeEncoder : IVideoEncoder
    {
        public event Action<EncodedAccessUnit>? AccessUnitReady { add {} remove {} }
        public TaskCompletionSource KeyRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void RequestKeyFrame() => KeyRequested.TrySetResult();
    }

    [Fact]
    public async Task Pli_Triggers_Keyframe_Request_On_Remote()
    {
        await using var chA = new InMemoryControlChannel();
        await using var chB = new InMemoryControlChannel();
        chA.MessageReceived += m => chB.SendReliableAsync(m);
        chB.MessageReceived += m => chA.SendReliableAsync(m);
        var mgrA = new NegotiationManager(chA);
        var mgrB = new NegotiationManager(chB);
        var encB = new FakeEncoder();
        mgrB.AttachEncoder(encB);
        var cfg = new VideoSessionConfig(640, 360, 500_000, 30);
        await mgrA.CreateOfferAsync(cfg);
        await mgrA.RequestKeyFrameAsync();
        await encB.KeyRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
