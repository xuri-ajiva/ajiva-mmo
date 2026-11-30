using System.Diagnostics;
using System.Net;
using Common;
using Common.Networking;
using Common.Networking.AjivaQuic;
using Common.Networking.Link;
using Common.SpacialPartitioning;
using Polly;
using Server.Common.Config;
using Server.Common.Management;
using Server.Common.Networking;
using Server.Common.Rpc;
using Server.Common.SpacialPartitioning;

namespace Server.Management;

/// <summary>This worker's connection to the cluster manager: registers, gets its region, follows the cluster maps.</summary>
public partial class ClusterManagerClient(
    ILogger<ClusterManagerClient> logger,
    QFactory factory,
    Instrumentation instrumentation,
    ServerConfiguration configuration,
    ClusterStateCache clusterStateCache,
    WorkerManagementServer mmServer,
    ILinkTokenIssuer? tokenIssuer = null) : IHostedLifecycleService, IClusterWorker, IClusterMapListener
{
    /// <summary>Only checked in the handshake; every connection attempt mints a new one.</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);

    // Created in StartingAsync: creating a client resolves the RPC registry, which resolves this class.
    private QClient? _client;

    private QClient Client => _client ?? throw new InvalidOperationException("Not started.");

    public void ReadyServer(IPEndPoint gameLocalEndPoint) => Client.GetProxy<IClusterRegistry>().Ready(null!, gameLocalEndPoint.Port);

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        if (tokenIssuer is null)
            throw new InvalidOperationException(
                $"No {LinkTokenSigner.ConfigurationKey} configured, so this worker can't join the cluster. " +
                "Start it through the Aspire app host or set the cluster's token key.");

        mmServer.Client = this;
        _client = factory.CreateClient();
        _client.HandlePacketsAsync();
        await Policy.Handle<Exception>()
            .WaitAndRetryForeverAsync(_ => TimeSpan.FromSeconds(5),
                (exception, timeSpan) => logger.LogWarning(exception,
                    "Failed to connect to ClusterManager, retrying in {TimeSpan}", timeSpan))
            .ExecuteAsync(async ct =>
            {
                _client.AccessToken = tokenIssuer.Issue(new LinkTokenClaims(LinkRole.Cluster, []), TokenLifetime);
                await _client.ConnectAsync(instrumentation, configuration.ClusterManagerAddress, ct);
            }, cancellationToken);
    }

    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        await mmServer.Server.WaitForReady();
        logger.LogInformation("Registering server with ClusterManager");
        Client.GetProxy<IClusterRegistry>().Register(null!, Guid.NewGuid().ToString("D"),
            mmServer.LocalEndPoint!.Port, Stopwatch.GetTimestamp());
    }

    public void Init(ServerId serverId, SpacialGridInfo gridInfo, RegionAssignment assignment, GlobalTickInfo tickInfo)
    {
        logger.LogDebug("ClusterManager assigned us server id {ServerId}", serverId);
        mmServer.InitServer(serverId, gridInfo, assignment, tickInfo);
    }

    public void ClusterMapUpdate(RegionAssignment[] assignments)
    {
        logger.LogDebug("Received cluster map update with {Count} assignments", assignments.Length);
        clusterStateCache.UpdateClusterMap(assignments);
        mmServer.NotifyServerListUpdated();
    }

    public void ServerMapUpdate(ServerInfo[] servers)
    {
        logger.LogDebug("Received server map update with {Count} servers", servers.Length);
        clusterStateCache.UpdateServerMap(servers);
        mmServer.NotifyServerListUpdated();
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
