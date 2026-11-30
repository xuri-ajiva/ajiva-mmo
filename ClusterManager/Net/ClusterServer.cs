using Common;
using Common.Networking.AjivaQuic;
using Common.Networking.Link;
using Common.SpacialPartitioning;
using Common.Systems;
using Server.Common.Config;
using Server.Common.Rpc;

namespace ClusterManager.Net;

/// <summary>
/// The cluster manager's management port: workers register here and get their region, tools observe the cluster.
/// </summary>
public partial class ClusterServer(
    ILogger<ClusterServer> logger,
    QFactory factory,
    ClusterConfiguration configuration,
    Instrumentation instrumentation,
    GatewayServer gatewayServer,
    ClusterMapService clusterMapService) : IHostedService, IClusterRegistry, IClusterObservation, QServerEventListener
{
    private readonly QServer _managementServer = factory.CreateServer(configuration.ManagementPort)
        .Serve<IClusterRegistry>(LinkRole.Cluster)
        .Serve<IClusterObservation>(LinkRole.Cluster | LinkRole.Management);

    private readonly SpacialGridInfo _spacialInfo = new(configuration.GridSize);

    private readonly HighResolutionTicker _ticker = new(configuration.TickInterval, instrumentation: instrumentation,
        start: true);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        gatewayServer.Cluster = this;
        _managementServer.Start(this);
        await _managementServer.WaitForReady();
        await gatewayServer.StartAsync();
        logger.LogInformation(
            "ClusterManager listening on ports {EntryPort} (clients) and {ManagementPort} (game servers)",
            configuration.EntryPort, configuration.ManagementPort);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await gatewayServer.StopAsync();
        await _managementServer.DisposeAsync();
    }
}
