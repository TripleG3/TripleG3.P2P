#if WINDOWS
using TripleG3.P2P.Maui;
using TripleG3.P2P.Maui.Platforms.Windows;
using Xunit;

namespace TripleG3.P2P.Maui.Tests;

public sealed class WindowsP2PSessionTests
{
    [Fact]
    public async Task PowerTransitionsRestartOnceAndDisposalDrainsWork()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var session = await WindowsP2PSession.StartAsync(async token =>
        {
            if (Interlocked.Increment(ref attempts) == 1) first.TrySetResult(); else second.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { if (Volatile.Read(ref attempts) == 2) drained.TrySetResult(); }
            return P2PSessionResult.Complete;
        }, cancellationToken: timeout.Token);
        try
        {
            await first.Task.WaitAsync(timeout.Token);
            session.QueuePowerTransition(false);
            session.QueuePowerTransition(false);
            await session.WhenIdleAsync().WaitAsync(timeout.Token);
            Assert.Equal(P2PSupervisorState.Suspended, session.Snapshot.State);
            session.QueuePowerTransition(true);
            session.QueuePowerTransition(true);
            await session.WhenIdleAsync().WaitAsync(timeout.Token);
            await second.Task.WaitAsync(timeout.Token);
            await session.DisposeAsync();
            await drained.Task.WaitAsync(timeout.Token);
            session.QueuePowerTransition(false);
            session.QueuePowerTransition(true);
            await session.WhenIdleAsync().WaitAsync(timeout.Token);
            Assert.Equal(2, attempts);
            Assert.Null(session.LastError);
        }
        finally { await session.DisposeAsync(); }
    }

    [Fact]
    public async Task DisposeDuringSuspendDoesNotStartQueuedResume()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var session = await WindowsP2PSession.StartAsync(async token =>
        {
            Interlocked.Increment(ref attempts);
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cleanup.TrySetResult();
                await release.Task;
            }
            return P2PSessionResult.Complete;
        }, cancellationToken: timeout.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            session.QueuePowerTransition(false);
            await cleanup.Task.WaitAsync(timeout.Token);
            session.QueuePowerTransition(true);
            Task disposing = session.DisposeAsync().AsTask();
            release.TrySetResult();
            await disposing.WaitAsync(timeout.Token);
            Assert.Equal(1, attempts);
        }
        finally { release.TrySetResult(); await session.DisposeAsync(); }
    }
}
#endif
