#if !WINDOWS
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using TripleG3.P2P.Maui;
using Xunit;

namespace TripleG3.P2P.Maui.Tests;

public class P2PWindowLifecycleTests
{
    [Fact]
    public async Task AllWindowsMustStopBeforeSuspendingAndDestroyDetaches()
    {
        var firstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using var supervisor = new P2PSessionSupervisor(async token =>
        {
            if (Interlocked.Increment(ref attempts) == 1) firstAttempt.TrySetResult(); else secondAttempt.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return P2PSessionResult.Complete;
        });
        await using var lifecycle = new P2PWindowLifecycle(supervisor);
        var first = new Window();
        var second = new Window();
        lifecycle.Attach(first);
        lifecycle.Attach(second);
        ((IWindow)first).Created();
        ((IWindow)second).Created();
        ((IWindow)first).Activated();
        ((IWindow)second).Activated();
        await lifecycle.WhenIdleAsync();
        await supervisor.StartAsync();
        await firstAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ((IWindow)first).Deactivated();
        ((IWindow)first).Stopped();
        await lifecycle.WhenIdleAsync();
        Assert.NotEqual(P2PSupervisorState.Suspended, supervisor.Snapshot.State);
        ((IWindow)second).Stopped();
        await lifecycle.WhenIdleAsync();
        Assert.Equal(P2PSupervisorState.Suspended, supervisor.Snapshot.State);
        ((IWindow)first).Resumed();
        await lifecycle.WhenIdleAsync();
        await secondAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ((IWindow)first).Destroying();
        await lifecycle.WhenIdleAsync();
        Assert.Equal(P2PSupervisorState.Suspended, supervisor.Snapshot.State);
        await supervisor.StopAsync();
        Assert.Equal(2, attempts);
        Assert.Null(lifecycle.LastError);
    }
}
#endif
