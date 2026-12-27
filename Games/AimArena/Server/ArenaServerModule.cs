using Engine.Common.Core.Games;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Engine.Server.GameServer.Games;

namespace AimArena.Server;

public sealed class ArenaServerModule : IGameModule
{
    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddGameSystem<ArenaSystem>();
        services.AddArenaClientProxy();
    }
}
