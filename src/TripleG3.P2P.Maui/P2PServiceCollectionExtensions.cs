using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TripleG3.P2P.Maui;

/// <summary>Optional application composition helpers; registration never starts network operations.</summary>
public static class P2PServiceCollectionExtensions
{
    /// <summary>Registers one host-provided, application-owned supervisor and its window tracker.</summary>
    public static IServiceCollection AddP2PLifecycle(this IServiceCollection services,
        Func<IServiceProvider, P2PSessionSupervisor> createSupervisor)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(createSupervisor);
        services.TryAddSingleton(createSupervisor);
        services.TryAddSingleton<P2PWindowLifecycle>(provider => new P2PWindowLifecycle(provider.GetRequiredService<P2PSessionSupervisor>()));
        return services;
    }
}
