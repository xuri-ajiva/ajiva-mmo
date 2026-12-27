using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Engine.Common.Core.Networking.Rpc;

public static class RpcServiceCollectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TImple"/> as this side's implementation of <typeparamref name="TSystem"/>.
    /// One class may implement several systems; call this once per system and the same singleton is used.
    /// </summary>
    public static IServiceCollection AddAsRpcSystem<TSystem, TImple>(this IServiceCollection services)
        where TSystem : class, IRpcSystem where TImple : class, TSystem
    {
        var descriptor = RpcSystemDescriptors.Get<TSystem>();
        services.TryAddSingleton<TImple>();
        services.AddSingleton<TSystem>(provider => provider.GetRequiredService<TImple>());
        services.AddSingleton(provider =>
            new RpcImplementationRegistration(descriptor, provider.GetRequiredService<TImple>()));
        return services;
    }

    /// <summary>Used by the generated <c>Add{Name}Proxy()</c> extensions.</summary>
    public static IServiceCollection AddRpcProxy(IServiceCollection services, IRpcSystemDescriptor descriptor)
    {
        services.AddSingleton(new RpcProxyRegistration(descriptor));
        return services;
    }
}
