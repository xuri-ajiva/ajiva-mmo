using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using Engine.Server.Core.Config;
using Engine.Server.Core.Rpc;

namespace Engine.Server.ClusterManager.Net;

/// <summary>
/// The cluster manager's management port: workers register here and get their region, tools observe the cluster.
/// </summary>
public partial class ClusterServer(
    ILogger<ClusterServer> logger,
    LinkEndpointFactory factory,
    ClusterConfiguration configuration,
    Instrumentation instrumentation,
    GatewayServer gatewayServer,
    ClusterMapService clusterMapService,
    ClusterMetrics metrics) : IHostedService, QServerEventListener
{
    // Created in StartAsync: the per-connection factories need this instance.
    private LinkServer? _managementServer;

    private readonly SpacialGridInfo _spacialInfo = new(configuration.GridSize);

    private readonly HighResolutionTicker _ticker = new(configuration.TickInterval, instrumentation: instrumentation,
        start: true);

    /// <summary>When the cluster's tick 0 is scheduled, as a Stopwatch timestamp; every worker's ticks follow it.</summary>
    internal i64 TickZeroTimestamp => _ticker.TickZeroTimestamp;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        gatewayServer.Cluster = this;
        _managementServer = factory.CreateServer(configuration.ManagementPort)
            .Serve<IClusterRegistry>(LinkRole.Cluster, Peer)
            .Serve<IClusterObservation>(LinkRole.Cluster | LinkRole.Management, Peer)
            .Serve<IClusterControl>(LinkRole.Management, Peer)
            .Serve<IClusterClock>(LinkRole.Cluster, Peer)
            .Calls<IClusterWorker>(LinkRole.Cluster)
            .Calls<IClusterClockListener>(LinkRole.Cluster)
            .Calls<IClusterMapListener>(LinkRole.Cluster | LinkRole.Management);
        _managementServer.Start(this);
        await Task.WhenAll(_managementServer.WaitForReady(), gatewayServer.StartAsync());
        logger.LogInformation(
            "ClusterManager listening on ports {EntryPort} (clients) and {ManagementPort} (game servers)",
            configuration.EntryPort, configuration.ManagementPort);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await gatewayServer.StopAsync();
        if (_managementServer is not null)
            await _managementServer.DisposeAsync();
    }
}
