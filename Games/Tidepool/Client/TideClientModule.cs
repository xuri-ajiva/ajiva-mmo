using Engine.Client.Desktop.Platform;
using Engine.Client.Core.Game;
using Engine.Common.Core.Games;
using Engine.Common.Core.Networking.Rpc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tidepool.Client;

public sealed class TideClientModule : IGameModule
{
    public void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new PlayerSettings { MoveThemselves = false });
        services.AddAsRpcSystem<ITideClient, TideInbox>();
        services.AddTidePlayerProxy();
        services.AddSingleton<Anglers>();
        services.AddSingleton(new PlayerName(configuration["Game:PlayerName"] ?? ""));
        services.AddGameLayer<TidePlay>();
        services.AddSingleton<IViewportOverlay, TideHud>();
    }
}

/// <param name="Wanted">Empty for one that the server makes up.</param>
public sealed record PlayerName(string Wanted);
