using System.Net;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Systems;
using Engine.Server.GameServer.Border;
using Engine.Server.Core;
using Engine.Server.Core.Rpc;

namespace Engine.Server.GameServer.Systems;

/// <summary>
/// The management port: tools such as the editor connect here with a <see cref="LinkRole.Management"/> token,
/// neighbouring workers with a <see cref="LinkRole.Cluster"/> one (<see cref="IBorder"/>).
/// </summary>
/// <remarks>
/// Like the game port, the server belongs to this game instance's scope (<paramref name="services"/>), so it serves
/// the instance's <see cref="IWorkerSpawn"/> (its <see cref="TransactionSystem"/>) and <see cref="IWorkerDiagnostics"/>
/// (the <see cref="Core.GameServerInstance"/>). Calls are dispatched from <see cref="Tick"/> under the world lock.
/// </remarks>
public sealed class ManagementSystem(
    ILogger<ManagementSystem> logger,
    LinkEndpointFactory linkEndpointFactory,
    IServiceProvider services,
    NServerEcs world)
    : IServerSystem, QServerEventListener, IAsyncDisposable
{
    private readonly LinkServer _server = linkEndpointFactory.CreateServer(0, services)
        .Serve<IWorkerSpawn>(LinkRole.Management)
        .Serve<IWorkerDiagnostics>(LinkRole.Management)
        .Serve<IBorder>(LinkRole.Cluster, connection =>
            connection.Session(() => new BorderInbox(services.GetRequiredService<BorderSystem>().Handover)))
        .Calls<ISpawnCoordinator>(LinkRole.Management);

    public IPEndPoint? LocalEndPoint => _server.LocalEndPoint;

    public async Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        _server.UseManualPacketHandling();
        _server.Start(this);
        await _server.WaitForReady();
        logger.LogInformation("Management port listening on {EndPoint}", _server.LocalEndPoint);
    }

    public void Tick(UpdateInfo info)
    {
        using var poll = Instrumentation.NamedTrace("PollManagement");
        world.DoLocked(_server.HandlePackets);
    }

    public async Task StopAsync(CancellationToken token = default)
    {
        _server.Stop();
        await _server.WaitForShutdown();
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    public void OnClientConnected(LinkServer server, LinkServerConnection connection) =>
        logger.LogInformation("Management peer connected: {RemoteEndPoint} ({Access})", connection.RemoteEndPoint,
            connection.Access);

    public void OnClientDisconnected(LinkServerConnection connection) =>
        logger.LogInformation("Management peer disconnected: {RemoteEndPoint} ({Reason})", connection.RemoteEndPoint,
            connection.LastDisconnect);

    public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception) =>
        logger.LogWarning(exception, "Management connection failed: {RemoteEndPoint}", connection);
}
