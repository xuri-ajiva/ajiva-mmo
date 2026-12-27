using System.Diagnostics;
using System.Numerics;
using Engine.Client.Core.Game;
using Engine.Client.Core.Networking;
using Engine.Common.Core;
using Engine.Common.Core.Config;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using Engine.Server.Core.Rpc;
using Engine.Server.Core.SpacialPartitioning;
using Engine.Common.Core.Assets;

namespace Engine.Editor.Management;

/// <summary>
/// The editor's management side: it watches the cluster through the cluster manager and talks to each ready
/// worker's management port, for example to spawn prefabs across workers.
/// </summary>
/// <remarks>
/// Every management connection is polled on the render cycle, the thread ImGui runs on. So the callbacks,
/// <see cref="Servers"/> and the editor widgets all run on one thread and need no locks.
/// </remarks>
public sealed class ManagementClient(
    ClientConfiguration config,
    ILogger<ManagementClient> logger,
    ClientGameLogic game,
    LinkEndpointFactory factory,
    Instrumentation instrumentation,
    PeriodicUpdater updater,
    ILinkTokenIssuer? tokenIssuer = null) : IHostedLifecycleService, IClusterMapListener, ISpawnCoordinator
{
    /// <summary>Only checked in the handshake; every connection attempt mints a new one.</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan LeastReconnectDelay = TimeSpan.FromMilliseconds(100), MostReconnectDelay = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<ServerId, PerServerManagementWorker> _servers = [];
    private readonly Dictionary<TransactionId, SpawnCollector> _spawns = [];

    // Created in StartedAsync: creating a client resolves the RPC registry, which resolves this class.
    private LinkClient? _clusterManager;
    private PeriodicUpdater.UpdateHandle? _pollHandle;

    public ConnectionState ClusterState => _clusterManager?.State ?? ConnectionState.Disconnected;

    /// <summary>Tells the cluster manager to switch all workers and connected clients to <paramref name="level"/>.</summary>
    public bool SwitchLevel(string level, bool clearEntities)
    {
        if (_clusterManager is not { IsConnected: true } || string.IsNullOrWhiteSpace(level)) return false;
        try
        {
            _clusterManager.GetProxy<IClusterControl>().SwitchLevel(level.Trim(), clearEntities);
            return true;
        }
        catch (RpcException e)
        {
            logger.LogWarning(e, "Could not switch cluster level to {Level}", level);
            return false;
        }
    }

    /// <summary>The workers in the cluster. Render thread only.</summary>
    public IReadOnlyDictionary<ServerId, PerServerManagementWorker> Servers => _servers;

    private sealed class SpawnCollector
    {
        public HashSet<ServerId> Waiting { get; } = [];
        public List<IWorkerSpawn> Participants { get; } = [];
        public u64 MaxReadyTick { get; set; }
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(config.ClusterManagerAddress)) return Task.CompletedTask;
        if (tokenIssuer is null)
        {
            logger.LogWarning("No {Key} configured, so cluster management is off. Start the editor through the " +
                              "Aspire app host or set the cluster's token key.", LinkTokenSigner.ConfigurationKey);
            return Task.CompletedTask;
        }

        _clusterManager = factory.CreateClient();
        _pollHandle = updater.RegisterUpdate(UpdateCycle.Render, _ => Poll());
        _ = Task.Run(() => ObserveClusterAsync(_clusterManager, config.ClusterManagerAddress, _cts.Token));
        return Task.CompletedTask;
    }

    private LinkAccessToken MintToken() =>
        tokenIssuer!.Issue(new LinkTokenClaims(LinkRole.Management, []), TokenLifetime);

    /// <summary>Keeps a connection to the cluster manager until <paramref name="token"/> is cancelled.</summary>
    private async Task ObserveClusterAsync(LinkClient clusterManager, string address, CancellationToken token)
    {
        var delay = LeastReconnectDelay;
        while (!token.IsCancellationRequested)
        {
            var lost = new TaskCompletionSource<LinkDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDisconnected(LinkPeer _, LinkDisconnectInfo info) => lost.TrySetResult(info);
            clusterManager.Disconnected += OnDisconnected;
            try
            {
                clusterManager.AccessToken = MintToken();
                await clusterManager.ConnectAsync(instrumentation, address, token);
                clusterManager.GetProxy<IClusterObservation>().Observe();
                delay = LeastReconnectDelay;
                logger.LogWarning("Lost the cluster manager at {Address}: {Reason}", address, await lost.Task.WaitAsync(token));
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Can't observe the cluster at {Address}, retrying in {Delay}", address, delay);
            }
            finally
            {
                clusterManager.Disconnected -= OnDisconnected;
            }

            await Task.Delay(delay, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MostReconnectDelay.Ticks));
        }
    }

    private void Poll()
    {
        _clusterManager?.HandlePackets();
        foreach (var server in _servers.Values)
            server.Client?.HandlePackets();
    }

    public void ClusterMapUpdate(RegionAssignment[] assignments)
    {
        foreach (var region in assignments)
            GetOrAddServer(region.ServerId).Region = region;
    }

    public void ServerMapUpdate(ServerInfo[] servers)
    {
        var present = new HashSet<ServerId>();
        foreach (var info in servers)
        {
            present.Add(info.ServerId);
            var server = GetOrAddServer(info.ServerId);
            server.Server = info;
            server.UpdateConnection(MintToken);
        }

        foreach (var (id, server) in _servers.ToArray())
        {
            if (present.Contains(id)) continue;
            logger.LogInformation("Worker {ServerId} left the cluster", id);
            AbortSpawnsWaitingFor(id, "the worker left the cluster");
            server.Close();
            _servers.Remove(id);
        }
    }

    private PerServerManagementWorker GetOrAddServer(ServerId id)
    {
        if (!_servers.TryGetValue(id, out var server))
            _servers[id] = server = new PerServerManagementWorker(factory, instrumentation, logger);
        return server;
    }

    /// <summary>How far ahead <see cref="TraceClusterTick"/> picks its tick, so the call reaches every worker before it.</summary>
    private static readonly TimeSpan TracedTickLead = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Traces one global tick on every connected worker, and the editor's next update and frame, all in one trace.
    /// Render thread only.
    /// </summary>
    /// <param name="globalTicks">
    /// The cluster's tick schedule (<see cref="Engine.Client.Core.Networking.ClientNetworkManager.GlobalTicks"/>); without it
    /// each worker traces its next tick, which aren't quite the same one.
    /// </param>
    public void TraceClusterTick(TickSchedule? globalTicks)
    {
        u64 tick = globalTicks is { } schedule
            ? schedule.TickAt(Stopwatch.GetTimestamp() + (i64)(TracedTickLead.TotalSeconds * Stopwatch.Frequency)) + 1
            : 0;
        using var trace = instrumentation.BeginTrace(tick == 0 ? "cluster tick" : $"cluster tick {tick}");
        foreach (var server in _servers.Values)
        {
            try
            {
                server.Diagnostics?.TraceTick(tick);
            }
            catch (RpcException e)
            {
                logger.LogWarning(e, "Could not ask {ServerId} to trace its next tick", server.Server.ServerId);
            }
        }

        var parent = trace.Activity?.Context ?? default;
        updater.TraceNext(UpdateCycle.Update, parent);
        updater.TraceNext(UpdateCycle.Render, parent);
    }

    /// <summary>
    /// Spawns <paramref name="prefab"/> on a grid across every worker whose region intersects the test area, traced
    /// from here until every worker reports <see cref="Executed"/>. Render thread only.
    /// </summary>
    /// <param name="revision">The catalog revision every worker loads; 0 lets each take the latest it sees.</param>
    public void SpawnTestEntities(AssetId prefab, u64 revision)
    {
        using var trace = instrumentation.BeginTrace("spawn test entities");
        HyperAreaCoord area = new(new ChunkCoord(-2, 5, -2, 0), new ChunkExtent(4, 1, 4, 1));
        var size = game.Grid?.GridInfo.ChunkSize.ToVector4().AsVector3() ?? new Vector3(16, 16, 16);

        var targets = new List<(PerServerManagementWorker Server, Vector3 Min, Vector3 Max)>();
        foreach (var server in _servers.Values)
        {
            var spawnArea = area.Intersect(server.Region.Area);
            if (spawnArea.Extent.X <= 0 || spawnArea.Extent.Z <= 0) continue;
            if (server.Spawn is null)
            {
                logger.LogWarning("Not spawning: no management connection to {ServerId}, whose region is part of the area",
                    server.Server.ServerId);
                return;
            }

            targets.Add((server, spawnArea.Min.ToVector4().AsVector3() * size, spawnArea.Max.ToVector4().AsVector3() * size));
        }

        Spawn(prefab, revision, targets, 2);
    }

    /// <summary>Spawns one <paramref name="prefab"/>, on the worker whose region the place is in. Render thread only.</summary>
    /// <param name="revision">The catalog revision the worker loads; 0 is the latest it sees.</param>
    /// <returns>Why it can't, or null once the worker was asked; whether it could is in the log.</returns>
    public string? SpawnAt(AssetId prefab, u64 revision, Vector3 position)
    {
        if (game.Grid is not { } grid) return "Not connected to a game server yet.";
        using var trace = instrumentation.BeginTrace("spawn prefab");
        var chunk = grid.GetChunkCoord(position, 0);
        var owner = _servers.Values.FirstOrDefault(server => server.Region.Area.Contains(chunk));
        if (owner is null) return $"No server has the region around {position}.";
        if (owner.Spawn is null) return $"There is no management connection to {owner.Server.ServerId}, which has that region.";

        // The worker fills an area with a grid; one smaller than its spacing holds a single point.
        Spawn(prefab, revision, [(owner, position, position + Vector3.One)], 2);
        return null;
    }

    /// <summary>Whether there is a connection to change <paramref name="server"/>'s entities. Render thread only.</summary>
    public bool CanEdit(ServerId server) => _servers.GetValueOrDefault(server)?.Spawn is not null;

    /// <summary>
    /// Asks the server that has <paramref name="entity"/> to give it <paramref name="component"/>, a boxed
    /// <paramref name="type"/>, instead of the one it has, if any. Render thread only.
    /// </summary>
    /// <returns>False if there is no connection to it.</returns>
    public bool SetComponent(NetEntId entity, ComponentType type, object component) =>
        TryEdit(entity, worker => worker.SetComponent(entity.Entity, type.Id, type.ToData(component)));

    /// <summary>As <see cref="SetComponent"/>, but takes the component away.</summary>
    public bool RemoveComponent(NetEntId entity, ComponentType type) =>
        TryEdit(entity, worker => worker.RemoveComponent(entity.Entity, type.Id));

    /// <summary>Asks the server that has <paramref name="entity"/> to delete it. Render thread only.</summary>
    /// <returns>False if there is no connection to it.</returns>
    public bool DeleteEntity(NetEntId entity) => TryEdit(entity, worker => worker.DeleteEntity(entity.Entity));

    private bool TryEdit(NetEntId entity, Action<IWorkerSpawn> edit)
    {
        if (_servers.GetValueOrDefault(entity.Server)?.Spawn is not { } worker) return false;
        try
        {
            edit(worker);
            return true;
        }
        catch (RpcException e)
        {
            logger.LogWarning(e, "Could not send a change of {Entity}", entity);
            return false;
        }
    }

    private void Spawn(AssetId prefab, u64 revision, List<(PerServerManagementWorker Server, Vector3 Min, Vector3 Max)> targets,
        f32 spacing)
    {
        var transaction = new TransactionId(Guid.NewGuid());
        var collector = _spawns[transaction] = new SpawnCollector();
        foreach (var (server, min, max) in targets)
        {
            var spawn = server.Spawn!;
            collector.Waiting.Add(server.Server.ServerId);
            collector.Participants.Add(spawn);
            try
            {
                spawn.Prepare(transaction, prefab, revision, min, max, spacing);
            }
            catch (RpcException e)
            {
                logger.LogWarning(e, "Could not send the spawn request to {ServerId}", server.Server.ServerId);
                Abort(transaction, collector);
                return;
            }

            logger.LogInformation("Asked {ServerId} to prepare spawning from {Min} to {Max}", server.Server.ServerId, min, max);
        }

        logger.LogInformation("Spawn transaction {Transaction} sent to {Count} workers", transaction, targets.Count);
    }

    // Headroom above the highest ready tick so Execute reaches every worker before that tick elapses (~100 ms at 50 Hz).
    private const u64 SpawnExecuteTickMargin = 5;

    public void Prepared(TransactionId transaction, ServerId server, u64 readyTick)
    {
        if (!_spawns.TryGetValue(transaction, out var collector) || !collector.Waiting.Remove(server)) return;
        collector.MaxReadyTick = Math.Max(collector.MaxReadyTick, readyTick);
        if (collector.Waiting.Count > 0) return;

        var executeTick = collector.MaxReadyTick + SpawnExecuteTickMargin;
        logger.LogInformation("All workers ready for transaction {Transaction}, executing at tick {Tick}",
            transaction, executeTick);
        _spawns.Remove(transaction);
        foreach (var participant in collector.Participants)
        {
            try
            {
                participant.Execute(transaction, executeTick);
            }
            catch (RpcException e)
            {
                logger.LogWarning(e, "Could not send execute for transaction {Transaction}", transaction);
            }
        }
    }

    public void Executed(TransactionId transaction, ServerId server, u64 tick)
        => logger.LogInformation("Worker {ServerId} executed transaction {Transaction} at tick {Tick}", server,
            transaction, tick);

    public void Failed(TransactionId transaction, ServerId server, string reason)
    {
        logger.LogWarning("Worker {ServerId} failed transaction {Transaction}: {Reason}", server, transaction, reason);
        if (_spawns.TryGetValue(transaction, out var collector))
            Abort(transaction, collector);
    }

    private void AbortSpawnsWaitingFor(ServerId server, string reason)
    {
        foreach (var (transaction, collector) in _spawns.ToArray())
        {
            if (!collector.Waiting.Contains(server)) continue;
            logger.LogWarning("Aborting transaction {Transaction}: {Reason}", transaction, reason);
            Abort(transaction, collector);
        }
    }

    private void Abort(TransactionId transaction, SpawnCollector collector)
    {
        _spawns.Remove(transaction);
        foreach (var participant in collector.Participants)
        {
            try
            {
                participant.Abort(transaction);
            }
            catch (RpcException e)
            {
                logger.LogDebug(e, "Could not send abort for transaction {Transaction}", transaction);
            }
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => _cts.CancelAsync();
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        _pollHandle?.Dispose();
        foreach (var server in _servers.Values)
            server.Close();
        if (_clusterManager is not null)
            await _clusterManager.DisposeAsync();
        _cts.Dispose();
    }
}
