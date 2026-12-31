using Microsoft.Extensions.DependencyInjection;
using TripleG3.P2P.Maui;
using Xunit;

namespace TripleG3.P2P.Maui.Tests;

public sealed class P2PServiceCollectionExtensionsTests
{
    [Fact]
    public async Task RegistrationIsInertAndSharesApplicationOwnedInstances()
    {
        int runs = 0;
        var services = new ServiceCollection();
        services.AddP2PLifecycle(_ => new P2PSessionSupervisor(_ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(P2PSessionResult.Complete);
        }));
        await using var provider = services.BuildServiceProvider();
        var supervisor = provider.GetRequiredService<P2PSessionSupervisor>();
        Assert.Same(supervisor, provider.GetRequiredService<P2PSessionSupervisor>());
        Assert.Same(provider.GetRequiredService<P2PWindowLifecycle>(), provider.GetRequiredService<P2PWindowLifecycle>());
        Assert.Equal(0, runs);
        await supervisor.StartAsync();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (supervisor.Snapshot.State != P2PSupervisorState.Completed && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(P2PSupervisorState.Completed, supervisor.Snapshot.State);
        Assert.Equal(1, runs);
    }
}
