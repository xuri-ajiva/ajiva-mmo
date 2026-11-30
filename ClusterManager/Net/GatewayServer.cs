using Common.Networking.AjivaQuic;
using Common.Networking.Link;
using Common.Networking.Link.Auth;
using Common.Rpc;
using Common.SpacialPartitioning;
using Server.Common.Config;

namespace ClusterManager.Net;

/// <summary>The cluster manager's entry port: game clients join here and learn which game servers to connect to.</summary>
public partial class GatewayServer(
    ILogger<GatewayServer> logger,
    LinkEndpointFactory factory,
    ClusterConfiguration configuration) : QServerEventListener, IGateway
{
    private const string LevelName = "Sponza";

    private readonly LinkServer _gatewayServer = factory.CreateServer(configuration.EntryPort)
        .Serve<IGateway>(LinkRole.Public | LinkRole.Management)
        .Calls<IGatewayClient>(LinkRole.Public | LinkRole.Management);

    private readonly SpacialGridInfo _gridInfo = new(configuration.GridSize);

    public ClusterServer Cluster { get; internal set; } = null!;

    public async Task StartAsync()
    {
        _gatewayServer.Start(this);
        await _gatewayServer.WaitForReady();
    }

    public ValueTask StopAsync() => _gatewayServer.DisposeAsync();
}
