using Client.Desktop.Platform;
using Client.Game;
using Client.Renderer;
using Common.Games;
using Common.Networking.Rpc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AimArena.Client;

public sealed class ArenaClientModule : IGameModule
{
    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddAsRpcSystem<IArenaClient, ArenaInbox>();
        services.AddArenaPlayerProxy();
        services.AddSingleton<ArenaEffects>();
        services.AddSingleton<IDebugLineSource>(provider => provider.GetRequiredService<ArenaEffects>());
        services.AddGameLayer<ArenaPlay>();
        services.AddSingleton<IViewportOverlay, ArenaHud>();
    }
}
