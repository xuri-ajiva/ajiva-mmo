using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Config;

namespace Engine.Server.ClusterManager.Net;

/// <summary>The cluster manager's entry port: game clients join here and learn which game servers to connect to.</summary>
public partial class GatewayServer(
    ILogger<GatewayServer> logger,
    LinkEndpointFactory factory,
    ClusterConfiguration configuration,
    ClusterMetrics metrics) : QServerEventListener, IGateway, IGatewayClock
{
    private readonly LinkServer _gatewayServer = factory.CreateServer(configuration.EntryPort)
        .Serve<IGateway>(LinkRole.Public | LinkRole.Management)
        .Serve<IGatewayClock>(LinkRole.Public | LinkRole.Management)
        .Calls<IGatewayClient>(LinkRole.Public | LinkRole.Management)
        .Calls<IGatewayClockClient>(LinkRole.Public | LinkRole.Management);

    private readonly SpacialGridInfo _gridInfo = new(configuration.GridSize);

    public ClusterServer Cluster { get; internal set; } = null!;

    public async Task StartAsync()
    {
        _gatewayServer.Start(this);
        await _gatewayServer.WaitForReady();
    }

    public ValueTask StopAsync() => _gatewayServer.DisposeAsync();
}
