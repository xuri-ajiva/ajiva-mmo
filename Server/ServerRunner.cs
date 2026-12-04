using Common;
using Common.Config;
using Common.Networking.Rpc;
using Common.Rpc;
using Server.Core;
using Server.Management;
using Server.Systems;
using Server.Common.Assets;
using Server.Common.Config;
using Server.Common.Core;
using Server.Common.Management;
using Server.Common.Rpc;

namespace Server;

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

        if (config.Roles.HasFlag(ServerRoles.Worker)) AddWorker(services);
    }

    private static void AddWorker(IServiceCollection services)
    {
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

        services.AddScoped<GameServerInstanceConfig>();
        services.AddScoped<GameServerInstance>();
        services.AddScoped<IWorkerDiagnostics>(provider => provider.GetRequiredService<GameServerInstance>());

        // Server systems
        services.AddScoped<NetworkSystem>();
        services.AddWorldStreamProxy();
        services.AddLatencyClientProxy();
        services.AddScoped<ManagementSystem>();
        services.AddSpawnCoordinatorProxy();
        services.AddScoped<ChunkSystem>();
        services.AddScoped<GameLogicSystem>();
        services.AddScoped<SimplePhysicsSystem>();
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