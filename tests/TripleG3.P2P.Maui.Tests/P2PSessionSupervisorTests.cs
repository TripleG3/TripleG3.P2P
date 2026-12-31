using TripleG3.P2P.Maui;
using Xunit;

namespace TripleG3.P2P.Maui.Tests;

public class P2PSessionSupervisorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StartStopCancelsAndDrainsBeforeRestart()
    {
        int active = 0, max = 0, calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new P2PSessionSupervisor(async token =>
        {
            Interlocked.Increment(ref calls);
            int count = Interlocked.Increment(ref active);
            max = Math.Max(max, count);
            started.TrySetResult();
            try { await Task.Delay(Timeout, token); }
            finally { Interlocked.Decrement(ref active); }
            return P2PSessionResult.Complete;
        });
        Assert.Equal(0, calls);
        await supervisor.StartAsync();
        await started.Task.WaitAsync(Timeout);
        await supervisor.StartAsync();
        await supervisor.StopAsync();
        Assert.Equal(0, active);
        Assert.Equal(1, calls);
        Assert.Equal(1, max);
        Assert.Equal(P2PSupervisorState.Stopped, supervisor.Snapshot.State);
    }

    [Fact]
    public async Task BackgroundSuspendsAndForegroundRestartsWhenDesired()
    {
        int calls = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new P2PSessionSupervisor(async token =>
        {
            if (Interlocked.Increment(ref calls) == 1) first.TrySetResult(); else second.TrySetResult();
            await Task.Delay(Timeout, token);
            return P2PSessionResult.Complete;
        });
        await supervisor.StartAsync();
        await first.Task.WaitAsync(Timeout);
        await supervisor.SetForegroundAsync(false);
        Assert.Equal(P2PSupervisorState.Suspended, supervisor.Snapshot.State);
        await supervisor.SetForegroundAsync(true);
        await second.Task.WaitAsync(Timeout);
        await supervisor.StopAsync();
        await supervisor.SetForegroundAsync(false);
        await supervisor.SetForegroundAsync(true);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task PowerSuspendStopsAndResumeRestartsBackgroundSession()
    {
        int attempts = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new P2PSessionSupervisor(async token =>
        {
            if (Interlocked.Increment(ref attempts) == 1) first.TrySetResult(); else second.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            return P2PSessionResult.Complete;
        }, continueInBackground: true);
        await supervisor.StartAsync();
        await first.Task.WaitAsync(Timeout);
        await supervisor.SetForegroundAsync(false);
        await supervisor.SetSystemAvailableAsync(false);
        Assert.Equal(P2PSupervisorState.Suspended, supervisor.Snapshot.State);
        await supervisor.SetSystemAvailableAsync(true);
        await second.Task.WaitAsync(Timeout);
        await supervisor.StopAsync();
        await supervisor.SetSystemAvailableAsync(false);
        await supervisor.SetSystemAvailableAsync(true);
        Assert.Equal(2, attempts);
        Assert.Equal(P2PSupervisorState.Stopped, supervisor.Snapshot.State);
    }

    [Fact]
    public async Task PowerResumeDoesNotOverrideForegroundOnlyPolicy()
    {
        int attempts = 0;
        await using var supervisor = new P2PSessionSupervisor(async token =>
        {
            Interlocked.Increment(ref attempts);
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            return P2PSessionResult.Complete;
        });
        await supervisor.SetForegroundAsync(false);
        await supervisor.SetSystemAvailableAsync(false);
        await supervisor.StartAsync();
        await supervisor.SetSystemAvailableAsync(true);
        Assert.Equal(0, attempts);
        Assert.Equal(P2PSupervisorState.Suspended, supervisor.Snapshot.State);
    }

    [Fact]
    public async Task BackgroundContinuationDoesNotCancelSession()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelled = false;
        await using var supervisor = new P2PSessionSupervisor(async token =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout, token); }
            catch (OperationCanceledException) { cancelled = true; throw; }
            return P2PSessionResult.Complete;
        }, continueInBackground: true);
        await supervisor.StartAsync();
        await started.Task.WaitAsync(Timeout);
        await supervisor.SetForegroundAsync(false);
        Assert.False(cancelled);
        await supervisor.StopAsync();
        Assert.True(cancelled);
    }

    [Fact]
    public async Task RetryIsBoundedAndStopCancelsPendingDelay()
    {
        int calls = 0;
        var twice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new P2PSessionSupervisor(_ =>
        {
            if (Interlocked.Increment(ref calls) == 2) twice.TrySetResult();
            return Task.FromResult(P2PSessionResult.Retry);
        }, initialRetryDelay: TimeSpan.FromMilliseconds(15), maximumRetryDelay: TimeSpan.FromSeconds(1));
        await supervisor.StartAsync();
        await twice.Task.WaitAsync(Timeout);
        await supervisor.StopAsync();
        int stoppedAt = calls;
        await Task.Delay(100);
        Assert.Equal(stoppedAt, calls);
    }

    [Fact]
    public async Task FatalExceptionIsObservableAndNeverAutomaticallyRetried()
    {
        int calls = 0;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new P2PSessionSupervisor(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new UnauthorizedAccessException("not authorized");
        });
        supervisor.StateChanged += (_, s) => { if (s.State == P2PSupervisorState.Failed) failed.TrySetResult(); };
        await supervisor.StartAsync();
        await failed.Task.WaitAsync(Timeout);
        await supervisor.SetForegroundAsync(false);
        await supervisor.SetForegroundAsync(true);
        Assert.Equal(1, calls);
        Assert.IsType<UnauthorizedAccessException>(supervisor.Snapshot.Error);
    }

    [Fact]
    public async Task StopPreservesFailureDuringCancellationCleanup()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        await using var supervisor = new P2PSessionSupervisor(async token =>
        {
            started.TrySetResult();
            try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw cleanupFailure; }
            return P2PSessionResult.Complete;
        });
        await supervisor.StartAsync();
        await started.Task.WaitAsync(Timeout);
        await supervisor.StopAsync();
        Assert.Equal(P2PSupervisorState.Failed, supervisor.Snapshot.State);
        Assert.Same(cleanupFailure, supervisor.Snapshot.Error);
    }

    [Fact]
    public async Task StopWhileCancellationDrainsPreventsRestartOnResume()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var supervisor = new P2PSessionSupervisor(async token =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cleanupStarted.TrySetResult();
                await releaseCleanup.Task;
            }
            return P2PSessionResult.Complete;
        });
        await supervisor.StartAsync();
        await started.Task.WaitAsync(Timeout);
        var suspend = supervisor.SetForegroundAsync(false);
        await cleanupStarted.Task.WaitAsync(Timeout);
        var stop = supervisor.StopAsync();
        releaseCleanup.TrySetResult();
        await Task.WhenAll(suspend, stop).WaitAsync(Timeout);
        await supervisor.SetForegroundAsync(true);
        Assert.Equal(1, calls);
        Assert.Equal(P2PSupervisorState.Stopped, supervisor.Snapshot.State);
    }

    [Fact]
    public async Task DisposalPreservesFailureDetails()
    {
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new P2PSessionSupervisor(_ => throw new UnauthorizedAccessException("denied"));
        supervisor.StateChanged += (_, s) => { if (s.State == P2PSupervisorState.Failed) failed.TrySetResult(); };
        await supervisor.StartAsync();
        await failed.Task.WaitAsync(Timeout);
        await supervisor.DisposeAsync();
        Assert.Equal(P2PSupervisorState.Failed, supervisor.Snapshot.State);
        Assert.IsType<UnauthorizedAccessException>(supervisor.Snapshot.Error);
    }

    [Fact]
    public async Task ExplicitRestartAfterCompletionStartsAnotherAttempt()
    {
        int calls = 0;
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new P2PSessionSupervisor(_ =>
        {
            if (Interlocked.Increment(ref calls) == 2) restarted.TrySetResult();
            return Task.FromResult(P2PSessionResult.Complete);
        });
        supervisor.StateChanged += async (_, state) =>
        {
            if (state.State == P2PSupervisorState.Completed && Volatile.Read(ref calls) == 1)
                await supervisor.StartAsync();
        };
        await supervisor.StartAsync();
        await restarted.Task.WaitAsync(Timeout);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CompleteDoesNotRestartOnLifecycleChanges()
    {
        int calls = 0;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new P2PSessionSupervisor(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(P2PSessionResult.Complete);
        });
        supervisor.StateChanged += (_, s) => { if (s.State == P2PSupervisorState.Completed) completed.TrySetResult(); };
        await supervisor.StartAsync();
        await completed.Task.WaitAsync(Timeout);
        await supervisor.SetForegroundAsync(false);
        await supervisor.SetForegroundAsync(true);
        Assert.Equal(1, calls);
    }
}
