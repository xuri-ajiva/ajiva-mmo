using Engine.Common.Core.Systems;
using Engine.Common.Core.Games;

namespace Engine.Client.Core.Game;

/// <summary>
/// A layer of the game (<see cref="IGameModule"/>). The application puts it on its layer stack, after the engine's own
/// input and before the viewport.
/// </summary>
public interface IGameLayer : IAjivaLayer;

public static class GameLayerExtensions
{
    public static IServiceCollection AddGameLayer<T>(this IServiceCollection services) where T : class, IGameLayer
    {
        services.AddSingleton<T>();
        services.AddSingleton<IGameLayer>(provider => provider.GetRequiredService<T>());
        return services;
    }
}
