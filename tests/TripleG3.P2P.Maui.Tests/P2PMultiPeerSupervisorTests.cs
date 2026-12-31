using TripleG3.P2P.Maui;
using Xunit;

namespace TripleG3.P2P.Maui.Tests;

public class P2PMultiPeerSupervisorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task RegistrationIsInertAndCapacityBoundsConcurrentRunners()
    {
        var firstStarted = Signal();
        var secondStarted = Signal();
        var release = Signal();
        var calls = 0;
        await using var peers = new P2PMultiPeerSupervisor<string>(1);
        peers.Register("one", async (attempt, _) =>
        {
            Interlocked.Increment(ref calls);
            firstStarted.TrySetResult();
            try { await release.Task; return P2PSessionResult.Complete; }
            finally { attempt.MarkCleanupComplete(); }
        });
        peers.Register("two", (attempt, _) =>
        {
            Interlocked.Increment(ref calls);
            secondStarted.TrySetResult();
            attempt.MarkCleanupComplete();
            return Task.FromResult(P2PSessionResult.Complete);
        });
        Assert.Equal(0, calls);
        await peers.StartAsync("one");
        await firstStarted.Task.WaitAsync(Timeout);
        await peers.StartAsync("two");
        Assert.False(secondStarted.Task.IsCompleted);
        release.TrySetResult();
        await secondStarted.Task.WaitAsync(Timeout);
        await peers.StopAsync("one");
        await peers.StopAsync("two");
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RegistryCapacityIsBoundedIndependentlyOfRunnerCapacity()
    {
        await using var peers = new P2PMultiPeerSupervisor<int>(1, 2);
        peers.Register(1, (attempt, _) => { attempt.MarkCleanupComplete(); return Task.FromResult(P2PSessionResult.Complete); });
        peers.Register(2, (attempt, _) => { attempt.MarkCleanupComplete(); return Task.FromResult(P2PSessionResult.Complete); });
        Assert.Throws<InvalidOperationException>(() => peers.Register(3, (_, _) => Task.FromResult(P2PSessionResult.Complete)));
        await peers.RemoveAsync(1);
        peers.Register(3, (attempt, _) => { attempt.MarkCleanupComplete(); return Task.FromResult(P2PSessionResult.Complete); });
    }

    [Fact]
    public async Task FailureIsIsolatedAndRetryRequiresExplicitStart()
    {
        var failed = Signal();
        var succeeded = Signal();
        int failures = 0;
        await using var peers = new P2PMultiPeerSupervisor<string>(2);
        peers.Register("bad", (attempt, _) =>
        {
            Interlocked.Increment(ref failures);
            attempt.MarkCleanupComplete();
            failed.TrySetResult();
            throw new InvalidOperationException("failure");
        });
        peers.Register("good", (attempt, _) =>
        {
            attempt.MarkCleanupComplete();
            succeeded.TrySetResult();
            return Task.FromResult(P2PSessionResult.Complete);
        });
        await peers.StartAsync("bad");
        await peers.StartAsync("good");
        await Task.WhenAll(failed.Task, succeeded.Task).WaitAsync(Timeout);
        await peers.StopAsync("bad");
        await peers.StopAsync("good");
        Assert.Equal(P2PSupervisorState.Failed, peers.GetSnapshot("bad").State);
        Assert.Equal(1, failures);
    }

    [Fact]
    public async Task RemovalWaitsForWorkerAndPreventsSameKeyReplacement()
    {
        var started = Signal();
        var cleanupStarted = Signal();
        var releaseCleanup = Signal();
        await using var peers = new P2PMultiPeerSupervisor<string>(2);
        peers.Register("a", async (attempt, token) =>
        {
            started.TrySetResult();
            try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token); }
            finally
            {
                cleanupStarted.TrySetResult();
                await releaseCleanup.Task;
                attempt.MarkCleanupComplete();
            }
            return P2PSessionResult.Complete;
        });
        await peers.StartAsync("a");
        await started.Task.WaitAsync(Timeout);
        var removal = peers.RemoveAsync("a");
        await cleanupStarted.Task.WaitAsync(Timeout);
        Assert.False(removal.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => peers.Register("a", (_, _) => Task.FromResult(P2PSessionResult.Complete)));
        releaseCleanup.TrySetResult();
        await removal.WaitAsync(Timeout);
        peers.Register("a", (attempt, _) => { attempt.MarkCleanupComplete(); return Task.FromResult(P2PSessionResult.Complete); });
        await peers.RemoveAsync("a");
    }

    [Fact]
    public async Task UnconfirmedCleanupRetainsKeyAndCapacityUntilExplicitAttestation()
    {
        var returned = Signal();
        var nextStarted = Signal();
        P2PPeerAttempt<string>? saved = null;
        await using var peers = new P2PMultiPeerSupervisor<string>(1);
        peers.Register("uncertain", (attempt, _) =>
        {
            saved = attempt;
            returned.TrySetResult();
            throw new InvalidOperationException("cleanup failed");
        });
        peers.Register("next", (attempt, _) =>
        {
            nextStarted.TrySetResult();
            attempt.MarkCleanupComplete();
            return Task.FromResult(P2PSessionResult.Complete);
        });
        await peers.StartAsync("uncertain");
        await returned.Task.WaitAsync(Timeout);
        await Assert.ThrowsAsync<InvalidOperationException>(() => peers.RemoveAsync("uncertain"));
        Assert.Throws<InvalidOperationException>(() => peers.Register("uncertain", (_, _) => Task.FromResult(P2PSessionResult.Complete)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => peers.StartAsync("uncertain"));
        await peers.StartAsync("next");
        Assert.False(nextStarted.Task.IsCompleted);
        Assert.NotNull(saved);
        saved.MarkCleanupComplete();
        saved.MarkCleanupComplete();
        await nextStarted.Task.WaitAsync(Timeout);
        await peers.RemoveAsync("uncertain");
        await peers.RemoveAsync("next");
    }

    [Fact]
    public async Task CancellingAQueuedPeerDoesNotConsumeCapacityOrAffectAnotherKey()
    {
        var firstStarted = Signal();
        var firstRelease = Signal();
        var queuedCalls = 0;
        await using var peers = new P2PMultiPeerSupervisor<int>(1);
        peers.Register(1, async (attempt, _) =>
        {
            firstStarted.TrySetResult();
            try { await firstRelease.Task; return P2PSessionResult.Complete; }
            finally { attempt.MarkCleanupComplete(); }
        });
        peers.Register(2, (attempt, _) =>
        {
            Interlocked.Increment(ref queuedCalls);
            attempt.MarkCleanupComplete();
            return Task.FromResult(P2PSessionResult.Complete);
        });
        await peers.StartAsync(1);
        await firstStarted.Task.WaitAsync(Timeout);
        await peers.StartAsync(2);
        await peers.StopAsync(2).WaitAsync(Timeout);
        Assert.Equal(0, queuedCalls);
        firstRelease.TrySetResult();
        await peers.RemoveAsync(1);
        await peers.RemoveAsync(2);
    }

    [Fact]
    public async Task CancellationCallbackFailurePermanentlyRetainsKey()
    {
        var started = Signal();
        var peers = new P2PMultiPeerSupervisor<int>(1);
        peers.Register(1, async (attempt, token) =>
        {
            using var registration = token.Register(() => throw new InvalidOperationException("callback failed"));
            started.TrySetResult();
            try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token); }
            finally { attempt.MarkCleanupComplete(); }
            return P2PSessionResult.Complete;
        });
        await peers.StartAsync(1);
        await started.Task.WaitAsync(Timeout);
        await Assert.ThrowsAsync<InvalidOperationException>(() => peers.StopAsync(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => peers.RemoveAsync(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => peers.StartAsync(1));
        Assert.Throws<InvalidOperationException>(() => peers.Register(1, (_, _) => Task.FromResult(P2PSessionResult.Complete)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await peers.DisposeAsync());
    }

    [Fact]
    public async Task DisposalRetainsUncertainCleanupAndCanBeRetried()
    {
        var started = Signal();
        P2PPeerAttempt<int>? saved = null;
        var peers = new P2PMultiPeerSupervisor<int>(1);
        peers.Register(1, async (attempt, token) =>
        {
            saved = attempt;
            started.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            return P2PSessionResult.Complete;
        });
        await peers.StartAsync(1);
        await started.Task.WaitAsync(Timeout);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await peers.DisposeAsync());
        Assert.Throws<ObjectDisposedException>(() => peers.Register(1, (_, _) => Task.FromResult(P2PSessionResult.Complete)));
        Assert.NotNull(saved);
        saved.MarkCleanupComplete();
        await peers.DisposeAsync();
    }
}
