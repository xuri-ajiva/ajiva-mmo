using System.Collections.Concurrent;
using System.Net;
using Engine.Common.Core;
using Engine.Common.Core.Games;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.Systems;
using Engine.Server.GameServer;
using Engine.Server.GameServer.Games;
using Engine.Server.Core.Config;
using Engine.Server.Core;

namespace Engine.Server.GameServer.Systems;

/// <summary>
/// The game port: clients connect here, send their input and get the world streamed back by <see cref="ChunkSystem"/>.
/// </summary>
/// <remarks>
/// The server belongs to this game server instance's scope (<paramref name="services"/>). Each connection's
/// <see cref="IPlayerInput"/> and <see cref="ILatency"/> are its <see cref="ConnectionContext"/>. Calls are
/// dispatched from <see cref="Tick"/> under the world lock (except <see cref="INetworkLatency"/>, answered as it
/// arrives), so handlers can touch the ECS directly and
/// <see cref="_connectionContexts"/> is only ever changed or read under that lock.
/// </remarks>
public partial class NetworkSystem(
    ILogger<NetworkSystem> logger,
    LinkEndpointFactory linkEndpointFactory,
    IServiceProvider services,
    GameServerInstanceConfig config,
    NServerEcs world,
    PlayerSettings settings,
    ServerConfiguration server)
    : IServerSystem, IAsyncDisposable
{
    /// <summary>Who may connect to the game port.</summary>
    public const LinkRole PlayerRoles = LinkRole.Public | LinkRole.Management;

    private readonly LinkServer _server = linkEndpointFactory
        .CreateServer(new IPEndPoint(IPAddress.Any, 0), config.PlayerTransport, services)
        .Serve<ILatency>(PlayerRoles, connection => Player(connection, world, config.Id, logger))
        .Serve<INetworkLatency>(PlayerRoles, connection => new NetworkLatencyResponder(connection, logger))
        .Serve<IDestruction>(PlayerRoles, connection => new DestructionHandler(connection.GetProxy<IWorldStream>(),
            services.GetRequiredService<StructureSystem>()))
        .Calls<IWorldStream>(PlayerRoles)
        .Calls<ILatencyClient>(PlayerRoles)
        .Calls<INetworkLatencyClient>(PlayerRoles);
    internal readonly Dictionary<LinkServerConnection, ConnectionContext> _connectionContexts = new();
    private ChunkSystem _chunkSystem = null!;
    private IPlayerListener[] _listeners = [];

    /// <summary>
    /// Players that came or left since the last tick. Link reports them on thread pool threads, which must not wait
    /// for the world lock: with many at once none would be left for the network.
    /// </summary>
    private readonly ConcurrentQueue<(LinkServerConnection Connection, ConnectionContext? Joined)> _connectionChanges =
        new();

    public async Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        logger.LogInformation("Initializing network system");
        if (server.SendWorkers is { } workers) _server.SendWorkers = workers;
        _chunkSystem = manager.GetSystem<ChunkSystem>()!;
        if (settings.MoveThemselves)
            _server.Serve<IPlayerInput>(PlayerRoles, connection => Player(connection, world, config.Id, logger));
        _listeners = [.. services.GetServices<IPlayerListener>()];
        foreach (var rpc in services.GetServices<IPlayerRpc>()) rpc.AddTo(_server);
        _server.UseManualPacketHandling();
        _server.Start(this);
        await _server.WaitForReady();
        logger.LogInformation("Network system initialized on {EndPoint}", _server.LocalEndPoint);
    }

    public IPEndPoint? LocalEndPoint => _server.LocalEndPoint;

    /// <summary>Connected players. Read on the tick thread.</summary>
    public i32 PlayerCount => _connectionContexts.Count;

    /// <summary>The connected players. Read with the world's lock held.</summary>
    public IReadOnlyCollection<ConnectionContext> Players => _connectionContexts.Values;

    public Task StartAsync(CancellationToken token = default) => Task.CompletedTask;

    /// <summary>
    /// The tick starts: what its systems tell the players is kept, so that each player gets it in one packet at the end.
    /// </summary>
    public void BeginSendBatch() => _server.BeginSendBatch();

    /// <summary>
    /// The tick is over: background threads send what was kept. Waits for the tick before if that isn't sent yet. Call
    /// it without the world's lock.
    /// </summary>
    public void EndSendBatch()
    {
        using var send = Instrumentation.NamedTrace("EndSendBatch");
        _server.EndSendBatch();
    }

    public void Tick(UpdateInfo info)
    {
        using var poll = Instrumentation.NamedTrace("PollPackets");
        world.DoLocked(() =>
        {
            ApplyConnectionChanges();
            _server.HandlePackets();
        });
    }

    private void ApplyConnectionChanges()
    {
        while (_connectionChanges.TryDequeue(out var change))
        {
            if (change.Joined is { } joined)
            {
                _connectionContexts[change.Connection] = joined;
                foreach (var listener in _listeners) listener.Joined(joined);
            }
            else if (_connectionContexts.TryGetValue(change.Connection, out var left)) InternalRemovePlayer(left);
        }
    }

    public void RemovePlayer(ConnectionContext context) => world.DoLocked(() => InternalRemovePlayer(context));

    private void InternalRemovePlayer(ConnectionContext context)
    {
        if (!_connectionContexts.Remove(context.Connection)) return;
        foreach (var listener in _listeners) listener.Left(context);
        _chunkSystem.RemovePlayerFromChunks(context);
    }

    public async Task StopAsync(CancellationToken token = default)
    {
        _server.Stop();
        await _server.WaitForShutdown();
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        logger.LogInformation("Network system disposed");
    }
}
