using Engine.Common.Core;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Config;
using Engine.Common.Core.Games;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Server.GameServer.Border;
using Engine.Server.GameServer;
using Engine.Server.GameServer.Management;
using Engine.Server.GameServer.Systems;
using Engine.Server.GameServer.Visibility;
using Engine.Server.Core.Assets;
using Engine.Server.Core.Config;
using Engine.Server.Core;
using Engine.Server.Core.Management;
using Engine.Server.Core.Rpc;

namespace Engine.Server.GameServer;

public class ServerRunner
{
    public ServerRunner(IHostApplicationBuilder builder, ServerConfiguration config)
    {
        var services = builder.Services;

        services.AddSingleton(config);

        if (config.Roles.HasFlag(ServerRoles.Assets))
        {
            var assets = builder.Configuration.GetSection(AssetServerConfiguration.Section).Get<AssetServerConfiguration>()
                         ?? new AssetServerConfiguration();
            services.AddAssetServer(assets);
        }

        if (config.Roles.HasFlag(ServerRoles.Worker))
        {
            AddWorker(services, builder.Configuration.GetSection(AssetClientConfiguration.Section)
                .Get<AssetClientConfiguration>() ?? new AssetClientConfiguration());
            builder.AddGameModule();
        }
    }

    /// <param name="assets">
    /// Where the worker loads prefabs from (<c>Assets:Address</c>), with <c>Logic | Collision</c>. Without an address
    /// spawns fail at prepare.
    /// </param>
    private static void AddWorker(IServiceCollection services, AssetClientConfiguration assets)
    {
        services.AddAssetClient(assets);

        // Core services
        services.AddService<WorkerHost>();
        services.AddService<ClusterManagerClient>();
        services.AddAsRpcSystem<IClusterWorker, ClusterManagerClient>();
        services.AddAsRpcSystem<IClusterMapListener, ClusterManagerClient>();
        services.AddAsRpcSystem<IClusterClockListener, ClusterClock>();
        services.AddClusterRegistryProxy();
        services.AddClusterClockProxy();
        
        services.AddSingleton<ClusterStateCache>();
        services.AddSingleton<ServerMetrics>();
        services.AddSingleton<NServerEcs>();
        services.AddSingleton(new ViewSettings());
        services.AddSingleton(new PlayerSettings());

        services.AddScoped<GameServerInstanceConfig>();
        services.AddScoped<GameServerInstance>();
        services.AddScoped<IWorkerDiagnostics>(provider => provider.GetRequiredService<GameServerInstance>());

        // Server systems
        services.AddScoped<NetworkSystem>();
        services.AddWorldStreamProxy();
        services.AddLatencyClientProxy();
        services.AddNetworkLatencyClientProxy();
        services.AddScoped<ManagementSystem>();
        services.AddSpawnCoordinatorProxy();
        services.AddScoped<BorderSystem>();
        services.AddBorderProxy();
        services.AddScoped<ChunkSystem>();
        services.AddScoped<GameLogicSystem>();
        services.AddScoped<FreeMotionSystem>();
        services.AddScoped<PhysicsSystem>();
        services.AddScoped<StructureSystem>();
        services.AddScoped<TransactionSystem>();
        services.AddScoped<IWorkerSpawn>(provider => provider.GetRequiredService<TransactionSystem>());

        // System manager
        services.AddScoped<ISystemManager, ServerSystemManager>();
    }


    public async Task RunAsync(IHost app, CancellationToken token = default)
    {
        await app.RunAsync(token: token);
    }
}