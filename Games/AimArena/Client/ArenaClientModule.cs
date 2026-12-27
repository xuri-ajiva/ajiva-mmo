using Engine.Client.Audio;
using Engine.Client.Desktop.Platform;
using Engine.Client.Core.Game;
using Engine.Client.Renderer;
using Engine.Common.Core.Games;
using Engine.Common.Core.Networking.Rpc;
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
        services.AddSingleton(provider =>
        {
            var assets = provider.GetRequiredService<SoundAssets>();
            return new ArenaSounds(provider.GetRequiredService<IAudio>(), name => assets.Get(ArenaSounds.IdOf(name)));
        });
        services.AddSingleton<IImpactListener>(provider => provider.GetRequiredService<ArenaSounds>());
        services.AddSingleton<ArenaSteps>();
        services.AddGameLayer<ArenaPlay>();
        services.AddSingleton<IViewportOverlay, ArenaHud>();
    }
}
