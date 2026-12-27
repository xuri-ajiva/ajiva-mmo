using System.Net;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.SpacialPartitioning;
using Polly;
using Engine.Server.Core.Config;
using Engine.Server.Core.Management;
using Engine.Server.Core.Rpc;
using Engine.Server.Core.SpacialPartitioning;

namespace Engine.Server.GameServer.Management;

/// <summary>This worker's connection to the cluster manager: registers, gets its region, follows the cluster maps.</summary>
public partial class ClusterManagerClient(
    ILogger<ClusterManagerClient> logger,
    LinkEndpointFactory factory,
    Instrumentation instrumentation,
    ServerConfiguration configuration,
    ClusterStateCache clusterStateCache,
    WorkerHost host,
    ILinkTokenIssuer? tokenIssuer = null) : IHostedLifecycleService, IClusterWorker, IClusterMapListener
{
    /// <summary>Only checked in the handshake; every connection attempt mints a new one.</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);

    // Created in StartingAsync: creating a client resolves the RPC registry, which resolves this class.
    private LinkClient? _client;

    private LinkClient Client => _client ?? throw new InvalidOperationException("Not started.");

    public void ReadyServer(i32 gamePort, i32 managementPort) =>
        Client.GetProxy<IClusterRegistry>().Ready(gamePort, managementPort);

    /// <summary>The cluster manager's clock, answered on <see cref="ClusterClock"/>.</summary>
    public IClusterClock Clock => Client.GetProxy<IClusterClock>();

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        if (tokenIssuer is null)
            throw new InvalidOperationException(
                $"No {LinkTokenSigner.ConfigurationKey} configured, so this worker can't join the cluster. " +
                "Start it through the Aspire app host or set the cluster's token key.");

        host.Client = this;
        _client = factory.CreateClient();
        _client.HandlePacketsAsync();
        await Policy.Handle<Exception>()
            .WaitAndRetryForeverAsync(attempt => TimeSpan.FromMilliseconds(Math.Min(50 * Math.Pow(2, attempt - 1), 5000)),
                (exception, timeSpan) => logger.LogWarning(exception,
                    "Failed to connect to ClusterManager, retrying in {TimeSpan}", timeSpan))
            .ExecuteAsync(async ct =>
            {
                _client.AccessToken = tokenIssuer.Issue(new LinkTokenClaims(LinkRole.Cluster, []), TokenLifetime);
                await _client.ConnectAsync(instrumentation, configuration.ClusterManagerAddress, ct);
            }, cancellationToken);
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Registering server with ClusterManager");
        Client.GetProxy<IClusterRegistry>().Register(configuration.Name ?? Guid.NewGuid().ToString("D"));
        return Task.CompletedTask;
    }

    public void Init(ServerId serverId, SpacialGridInfo gridInfo, RegionAssignment assignment, string? level, u64 worldSeed,
        string playerTransport)
    {
        logger.LogDebug("ClusterManager assigned us server id {ServerId} (level {Level}, world seed {WorldSeed})", serverId, level, worldSeed);
        host.StartInstance(serverId, gridInfo, assignment, playerTransport, level, worldSeed);
    }

    public void LoadLevel(string level, bool clearEntities)
    {
        logger.LogInformation("ClusterManager requested level {Level} (clearEntities={ClearEntities})", level, clearEntities);
        host.LoadLevel(level, clearEntities);
    }

    public void ClusterMapUpdate(RegionAssignment[] assignments)
    {
        logger.LogDebug("Received cluster map update with {Count} assignments", assignments.Length);
        clusterStateCache.UpdateClusterMap(assignments);
    }

    public void ServerMapUpdate(ServerInfo[] servers)
    {
        logger.LogDebug("Received server map update with {Count} servers", servers.Length);
        clusterStateCache.UpdateServerMap(servers);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_client is not null)
            await _client.DisposeAsync();
    }

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
