using Engine.Common.Core.Ecs;
using Engine.Common.Core.Games;
using Engine.Common.Core.Networking.Link;
using Engine.Server.Core;
using Engine.Server.GameServer.Systems;

namespace Engine.Server.GameServer.Games;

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

/// <summary>Hears of players that come and go, at the start of a tick with the world's lock held.</summary>
public interface IPlayerListener
{
    /// <summary>It has no entity yet. Its first calls may have come already.</summary>
    void Joined(ConnectionContext player);

    /// <summary>It can't be told anything any more. Its entity is deleted after this.</summary>
    void Left(ConnectionContext player);
}

public static class GameSystemExtensions
{
    /// <summary>
    /// Adds a system of the game; also as its <see cref="IPlayerRpc"/>, <see cref="IPlayerListener"/> and
    /// <see cref="ITriggerListener"/>, if it is that.
    /// </summary>
    public static IServiceCollection AddGameSystem<T>(this IServiceCollection services) where T : class, IGameSystem
    {
        services.AddScoped<T>();
        services.AddScoped<IGameSystem>(provider => provider.GetRequiredService<T>());
        if (typeof(T).IsAssignableTo(typeof(IPlayerRpc)))
            services.AddScoped(provider => (IPlayerRpc)provider.GetRequiredService<T>());
        if (typeof(T).IsAssignableTo(typeof(IPlayerListener)))
            services.AddScoped(provider => (IPlayerListener)provider.GetRequiredService<T>());
        if (typeof(T).IsAssignableTo(typeof(ITriggerListener)))
            services.AddScoped(provider => (ITriggerListener)provider.GetRequiredService<T>());
        return services;
    }
}
