using Common.Games;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Server.Core;
using Server.Games;
using Server.Visibility;

namespace Tidepool.Server;

public sealed class TideServerModule : IGameModule
{
    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddGameSystem<TideSystem>();
        services.AddTideClientProxy();
        services.AddSingleton(new PlayerSettings { MoveThemselves = false });
        services.AddScoped(provider => ViewFor(provider.GetRequiredService<GameServerInstanceConfig>().GridInfo.ChunkSize.X));
    }

    /// <param name="chunkSize">In metres.</param>
    private static ViewSettings ViewFor(f32 chunkSize)
    {
        var chunks = TideWorld.Scale / chunkSize;
        return new ViewSettings
        {
            Shape = ViewShape.Round,
            Rings = [new ViewRing(TideWorld.NearRange * chunks, 1), new ViewRing(TideWorld.ViewRange * chunks, TideWorld.FarInterval)],
            KeepMargin = 0.5f,
        };
    }
}
