using TripleG3.P2P.Maui;
using Xunit;

namespace TripleG3.P2P.Maui.Tests;

public sealed class P2PSupervisorOptionsTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StopTimeoutRetainsOwnershipAndNeverAllowsReplacement()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var supervisor = new P2PSessionSupervisor(async _ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            return P2PSessionResult.Complete;
        }, new P2PSupervisorOptions { StopTimeout = TimeSpan.FromMilliseconds(100) });
        try
        {
            await supervisor.StartAsync();
            await entered.Task.WaitAsync(Deadline);
            await Assert.ThrowsAsync<TimeoutException>(() => supervisor.StopAsync());
            Assert.Equal(P2PSupervisorState.Failed, supervisor.Snapshot.State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StartAsync());
            release.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StopAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StopAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StartAsync());
            Assert.Equal(1, calls);
        }
        finally { release.TrySetResult(); await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync()); }
    }

    [Fact]
    public async Task ExplicitCleanupExceptionPreservesCancellationFailure()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new P2PCleanupException("cleanup uncertain", new OperationCanceledException());
        var supervisor = new P2PSessionSupervisor(async token =>
        {
            entered.TrySetResult();
            try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { throw error; }
            return P2PSessionResult.Complete;
        }, new P2PSupervisorOptions());
        await supervisor.StartAsync();
        await entered.Task.WaitAsync(Deadline);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StopAsync());
        Assert.Same(error, supervisor.Snapshot.Error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StartAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StopAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync());
    }

    [Fact]
    public async Task FailedCleanupCannotBeRestartedDuringConcurrentExplicitStart()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var supervisor = new P2PSessionSupervisor(async _ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            throw new P2PCleanupException("cleanup uncertain", new OperationCanceledException());
        }, new P2PSupervisorOptions());
        try
        {
            await supervisor.StartAsync();
            await entered.Task.WaitAsync(Deadline);
            release.TrySetResult();
            var deadline = DateTime.UtcNow.Add(Deadline);
            while (supervisor.Snapshot.State != P2PSupervisorState.Failed && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.Equal(P2PSupervisorState.Failed, supervisor.Snapshot.State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StartAsync());
            Assert.Equal(1, calls);
        }
        finally { release.TrySetResult(); await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync()); }
    }

    [Fact]
    public async Task UnclassifiedRunnerFailureRetainsOwnershipInStrictOptionsMode()
    {
        var supervisor = new P2PSessionSupervisor(_ => throw new IOException("unknown cleanup"), new P2PSupervisorOptions());
        await supervisor.StartAsync();
        var deadline = DateTime.UtcNow.Add(Deadline);
        while (supervisor.Snapshot.State != P2PSupervisorState.Failed && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(P2PSupervisorState.Failed, supervisor.Snapshot.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StartAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync());
    }

    [Fact]
    public async Task RetryCallbackCannotOverwriteTimedOutStop()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var supervisor = new P2PSessionSupervisor(_ => Task.FromResult(P2PSessionResult.Retry),
            new P2PSupervisorOptions { StopTimeout = TimeSpan.FromMilliseconds(100), RetryDelay = (_, _) =>
            {
                entered.TrySetResult();
                release.Wait();
                return TimeSpan.FromMilliseconds(10);
            } });
        try
        {
            await supervisor.StartAsync();
            await entered.Task.WaitAsync(Deadline);
            await Assert.ThrowsAsync<TimeoutException>(() => supervisor.StopAsync());
            release.Set();
            await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StopAsync());
            Assert.Equal(P2PSupervisorState.Failed, supervisor.Snapshot.State);
            Assert.IsType<TimeoutException>(supervisor.Snapshot.Error);
        }
        finally { release.Set(); await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync()); }
    }

    [Fact]
    public async Task RetryUsesInjectedTimeInsteadOfWallClock()
    {
        var clock = new P2PManualTimeProvider();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var supervisor = new P2PSessionSupervisor(_ =>
        {
            if (Interlocked.Increment(ref calls) == 2) { second.TrySetResult(); return Task.FromResult(P2PSessionResult.Complete); }
            return Task.FromResult(P2PSessionResult.Retry);
        }, new P2PSupervisorOptions { TimeProvider = clock, InitialRetryDelay = TimeSpan.FromSeconds(10) });
        await supervisor.StartAsync();
        await clock.TimerCreated.Task.WaitAsync(Deadline);
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(second.Task.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await second.Task.WaitAsync(Deadline);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RetryPolicyAndSafeDiagnosticsAreOptIn()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new System.Collections.Concurrent.ConcurrentQueue<P2PDiagnosticEvent>();
        int calls = 0, policyCalls = 0;
        await using var supervisor = new P2PSessionSupervisor(_ =>
            Task.FromResult(Interlocked.Increment(ref calls) == 1 ? P2PSessionResult.Retry : P2PSessionResult.Complete),
            new P2PSupervisorOptions { RetryDelay = (count, _) => { Assert.Equal(1, count); Interlocked.Increment(ref policyCalls); return TimeSpan.FromMilliseconds(10); } });
        supervisor.Diagnostic += (_, item) => { events.Enqueue(item); if (item.Stage == P2PDiagnosticStage.AttemptCompleted) completed.TrySetResult(); };
        await supervisor.StartAsync();
        await completed.Task.WaitAsync(Deadline);
        Assert.Equal(2, calls);
        Assert.Equal(1, policyCalls);
        Assert.All(events, item => Assert.NotEqual(Guid.Empty, item.AttemptId));
        Assert.Equal(P2PSupervisorState.Completed, supervisor.Snapshot.State);
    }
}
