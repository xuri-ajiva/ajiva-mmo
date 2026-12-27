using System.Net;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Server.Core.Rpc;
using Engine.Server.Core.SpacialPartitioning;

namespace Engine.Editor.Management;

/// <summary>
/// One worker as the editor sees it: its entries in the cluster maps and the editor's connection to its management
/// port. Only touched on the render thread (see <see cref="Engine.Editor.Management.ManagementClient"/>); connecting
/// and disposing run in the background.
/// </summary>
public sealed class PerServerManagementWorker(LinkEndpointFactory factory, Instrumentation instrumentation, ILogger logger)
{
    private IPEndPoint? _target;

    public ServerInfo Server { get; set; }
    public RegionAssignment Region { get; set; }
    public u32? RegionGizmoEntityId { get; set; }
    public LinkClient? Client { get; private set; }

    /// <summary>The worker's spawn system, or <c>null</c> while the management connection is down.</summary>
    public IWorkerSpawn? Spawn => Client is { IsConnected: true } client ? client.GetProxy<IWorkerSpawn>() : null;

    /// <summary>The worker's diagnostics system, or <c>null</c> while the management connection is down.</summary>
    public IWorkerDiagnostics? Diagnostics =>
        Client is { IsConnected: true } client ? client.GetProxy<IWorkerDiagnostics>() : null;

    /// <summary>
    /// Connects to the worker's management port once the worker is ready. Reconnects when the connection is down or
    /// the port changed (the worker started a new game instance). Called on every map update.
    /// </summary>
    public void UpdateConnection(Func<LinkAccessToken> mintToken)
    {
        if (!Server.IsReady || Server.ManagementPort == 0) return;

        var target = new IPEndPoint(IPAddress.Parse(Server.Address), Server.ManagementPort);
        if (!target.Equals(_target))
        {
            Close();
            _target = target;
            Client = factory.CreateClient(target);
        }

        var client = Client!;
        if (client.State != ConnectionState.Disconnected) return;

        client.AccessToken = mintToken();
        var serverId = Server.ServerId;
        _ = Task.Run(async () =>
        {
            try
            {
                await client.ConnectAsync(instrumentation);
                logger.LogInformation("Management connection to {ServerId} at {EndPoint} is up", serverId, target);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not connect to the management port of {ServerId} at {EndPoint}",
                    serverId, target);
            }
        });
    }

    /// <summary>Closes the management connection in the background.</summary>
    public void Close()
    {
        if (Client is not { } client) return;
        Client = null;
        _target = null;
        var serverId = Server.ServerId;
        _ = Task.Run(async () =>
        {
            try
            {
                await client.DisposeAsync();
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Closing the management connection to {ServerId} failed", serverId);
            }
        });
    }
}
