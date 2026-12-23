using Common.Ecs;
using Common.Games;
using Common.Networking.Link;
using Server.Common.Core;
using Server.Systems;

namespace Server.Games;

/// <summary>
/// A system of the game (<see cref="IGameModule"/>). Ticks after players' input was handled and before physics, in the
/// order the systems were added. It gets the engine's systems from the <see cref="ISystemManager"/> when it is initialized.
/// </summary>
public interface IGameSystem : IServerSystem;

/// <summary>What a game's clients and servers call on each other, on the port and connections of the engine's own calls.</summary>
public interface IPlayerRpc
{
    /// <summary>
    /// Adds what the server serves and calls, for <see cref="NetworkSystem.PlayerRoles"/>. Handlers run at the start of
    /// a tick with the world's lock held, unless their system says otherwise.
    /// </summary>
    void AddTo(LinkServer server);
}

public static class GameSystemExtensions
{
    /// <summary>
    /// Adds a system of the game; also as its <see cref="IPlayerRpc"/> and <see cref="ITriggerListener"/>, if it is that.
    /// </summary>
    public static IServiceCollection AddGameSystem<T>(this IServiceCollection services) where T : class, IGameSystem
    {
        services.AddScoped<T>();
        services.AddScoped<IGameSystem>(provider => provider.GetRequiredService<T>());
        if (typeof(T).IsAssignableTo(typeof(IPlayerRpc)))
            services.AddScoped(provider => (IPlayerRpc)provider.GetRequiredService<T>());
        if (typeof(T).IsAssignableTo(typeof(ITriggerListener)))
            services.AddScoped(provider => (ITriggerListener)provider.GetRequiredService<T>());
        return services;
    }
}
