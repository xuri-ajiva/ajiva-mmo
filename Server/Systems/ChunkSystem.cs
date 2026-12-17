using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Common;
using Common.Ecs;
using Common.Networking.Link;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.SpacialPartitioning;
using Common.Systems;
using Interception;
using Server.Core;
using Server.Common.Core;

namespace Server.Systems;

/// <summary>
/// Keeps entities in the chunk they are in and streams the chunks around each player to it.
/// </summary>
/// <remarks>
/// Every player remembers the world version it has seen of each chunk (<see cref="ConnectionContext.SeenChunks"/>), and
/// an update contains what changed since then. So which players get a chunk in which tick is only a question of
/// bandwidth, never of correctness.
/// </remarks>
public class ChunkSystem(
    ILogger<ChunkSystem> logger,
    NServerEcs world,
    GameServerInstanceConfig config,
    ServerMetrics metrics,
    RpcSystemRegistry registry)
    : IServerSystem
{
    /// <summary>Stands for a chunk the player doesn't have; real versions start at 1.</summary>
    private const u32 NothingSeen = 0;

    private ServerId _serverId = ServerId.Invalid;

    private NetworkSystem _networkSystem = null!;

    // Chunk visibility settings
    private const i32 MaxSendRangeChunks = 16;
    private const i32 MinSendRangeChunks = 4;
    private i32 _currentSendRangeChunks = MinSendRangeChunks;
    private i32 _rangeStep;
    private const i32 MaxRangeSteps = 100;

    /// <summary>The newest world version whose changes have been put into the grid.</summary>
    private u32 _gridVersion;

    // Reused every tick; only touched under the world lock.
    private readonly List<(ConnectionContext Context, ChunkCoord Chunk)> _playerChunks = [];
    private readonly List<(ConnectionContext Context, u32 Seen)> _recipients = [];
    private readonly List<EntityId> _left = [];
    private readonly List<NetEntId> _removed = [];
    private readonly List<NetEntId> _added = [];
    private readonly List<u8> _components = [];
    private readonly LinkMulticast<IWorldStream> _multicast = new(registry);

    public Task InitializeAsync(ISystemManager manager, CancellationToken token = default)
    {
        _networkSystem = manager.GetSystem<NetworkSystem>()!;
        logger.LogInformation("Chunk system initialized");
        return Task.CompletedTask;
    }

    public void Tick(UpdateInfo info)
    {
        _serverId = config.Id;
        using var update = Instrumentation.Trace(ActivityKind.Server);

        UpdateSendRange();

        using (Instrumentation.NamedTrace("SpatialPartitioning"))
            world.DoLocked(UpdateGrid);

        using (Instrumentation.NamedTrace("ChunkUpdates"))
            world.DoLocked(SendChunks);
    }

    /// <summary>
    /// Moves entities to the chunk of their position, and notes the chunks in which a component that clients get has
    /// changed. Systems only edit components; nobody has to tell the grid.
    /// </summary>
    [TraceInterception]
    public void UpdateGrid()
    {
        var since = _gridVersion;
        _gridVersion = world.CloseVersion();

        foreach (var entity in world.Position.ChangedSince(since))
        {
            if (!world.Spacial.Has(entity) || !world.Position.TryGet(entity, out var position)) continue;
            var chunk = world.Grid.GetChunkCoord(position.Value, position.Level);
            var previous = world.Spacial.Get(entity).CurrentChunk;
            if (chunk == previous) continue;
            world.Grid.MoveEntity(entity, previous, chunk, _gridVersion);
            world.Spacial.Edit(entity).CurrentChunk = chunk;
        }

        foreach (var store in world.Stores)
        {
            if ((store.Type.Sync & ComponentSync.Clients) == 0 || store.LastChanged <= since) continue;
            // Neighbouring ids are mostly spawned together, so the chunk is usually the one of the entity before.
            SpatialChunk? chunk = null;
            ChunkCoord coord = default;
            foreach (var entity in store.ChangedSince(since))
            {
                if (!world.Spacial.TryGet(entity, out var spacial)) continue;
                if (chunk is null || coord != spacial.CurrentChunk)
                    chunk = world.Grid.GetChunkData(coord = spacial.CurrentChunk);
                chunk.Touch(_gridVersion);
            }
        }
    }

    private void UpdateSendRange()
    {
        var t = (f32)_rangeStep / MaxRangeSteps; // 0..1
        _currentSendRangeChunks = (i32)(MinSendRangeChunks + t * (MaxSendRangeChunks - MinSendRangeChunks));
        _rangeStep = (_rangeStep + 1) % (MaxRangeSteps + 1);
    }

    // PROTOTYPE: checks every chunk against every player each tick. A real version keeps the subscribers of each chunk
    // and only updates them when a player crosses into another chunk.
    [TraceInterception]
    public void SendChunks()
    {
        _playerChunks.Clear();
        foreach (var context in _networkSystem._connectionContexts.Values)
        {
            var playerChunk = world.Grid.GetChunkCoord(context.Position.Value, context.Position.Level);
            _playerChunks.Add((context, playerChunk));
            UnloadFarChunks(context, playerChunk);
        }

        if (_playerChunks.Count == 0) return;
        i64 sent = 0, sentBytes = 0;
        foreach (var (coord, chunk) in world.Grid.Chunks)
        {
            _recipients.Clear();
            foreach (var (context, playerChunk) in _playerChunks)
            {
                if (playerChunk.PosDistanceTo(coord) > _currentSendRangeChunks) continue;
                if (!context.SeenChunks.TryGetValue(coord, out var seen))
                {
                    if (chunk.Entities.IsEmpty) continue;
                    seen = NothingSeen;
                }
                else if (seen >= chunk.LastChanged) continue;
                else if (!chunk.RemembersSince(seen)) seen = NothingSeen;

                _recipients.Add((context, seen));
                context.SeenChunks[coord] = _gridVersion;
            }

            // Players that have seen the same version get the same call, serialized once.
            _recipients.Sort(static (left, right) => left.Seen.CompareTo(right.Seen));
            var recipients = CollectionsMarshal.AsSpan(_recipients);
            while (!recipients.IsEmpty)
            {
                var seen = recipients[0].Seen;
                _multicast.Targets.Clear();
                while (!recipients.IsEmpty && recipients[0].Seen == seen)
                {
                    _multicast.Targets.Add(recipients[0].Context.Connection);
                    recipients = recipients[1..];
                }

                var (reached, bytes) = SendChunk(coord, chunk, seen);
                (sent, sentBytes) = (sent + reached, sentBytes + reached * bytes);
            }
        }

        metrics.ChunkUpdatesSent(sent, sentBytes);
    }

    private void UnloadFarChunks(ConnectionContext context, ChunkCoord playerChunk)
    {
        // Removing while enumerating a Dictionary is allowed.
        foreach (var coord in context.SeenChunks.Keys)
        {
            if (coord.PosDistanceTo(playerChunk) <= MaxSendRangeChunks) continue;
            context.SeenChunks.Remove(coord);
            try
            {
                context.World.ChunkUnload(coord);
            }
            catch (RpcException e) when (HandleSendFailure(context, e))
            {
            }
        }
    }

    /// <summary>Sends what changed after <paramref name="seen"/> to the multicast's targets.</summary>
    private (i64 Reached, i64 Bytes) SendChunk(ChunkCoord coord, SpatialChunk chunk, u32 seen)
    {
        _left.Clear();
        _removed.Clear();
        _added.Clear();
        _components.Clear();

        var known = chunk.MembersSince(seen);
        foreach (var entity in chunk.Entities[known..]) _added.Add(new NetEntId(_serverId, entity));
        EntityColumns.WriteChanges(_components, world, chunk.Entities, known, seen, ComponentSync.Clients,
            WireFrame.ForChunk(coord, world.Grid.GridInfo));

        if (seen == NothingSeen)
        {
            _multicast.Proxy.ChunkLoad(coord, CollectionsMarshal.AsSpan(_added), CollectionsMarshal.AsSpan(_components));
        }
        else
        {
            chunk.CollectLeft(seen, _left);
            foreach (var entity in _left) _removed.Add(new NetEntId(_serverId, entity));
            _multicast.Proxy.ChunkUpdate(coord, CollectionsMarshal.AsSpan(_removed), CollectionsMarshal.AsSpan(_added),
                CollectionsMarshal.AsSpan(_components));
        }

        foreach (var (target, error) in _multicast.Failures)
        {
            if (_networkSystem._connectionContexts.TryGetValue((LinkServerConnection)target, out var context) &&
                HandleSendFailure(context, error))
                continue;
            logger.LogError(error, "Could not send chunk {Chunk} to {Client}", coord, target);
        }

        return (_multicast.Targets.Count - _multicast.Failures.Count,
            (i64)(_removed.Count + _added.Count) * Unsafe.SizeOf<NetEntId>() + _components.Count);
    }

    /// <summary>The player left: its entity leaves its chunk, which the players that see it are told like any change.</summary>
    public void RemovePlayerFromChunks(ConnectionContext context)
    {
        context.SeenChunks.Clear();
        world.DeleteEntity(context.PrimaryEntity);
        context.PrimaryEntity = EntityId.Invalid;
    }

    /// <summary>A send to one player failed. Returns true if that is expected and the tick can go on.</summary>
    private bool HandleSendFailure(ConnectionContext context, RpcException exception)
    {
        switch (exception)
        {
            case RpcConnectionClosedException:
                return true; // leaving; NetworkSystem forgets it on disconnect
            case RpcSystemNotAvailableException:
                logger.LogWarning("Player {Client} doesn't implement {System}; kicking it", context, nameof(IWorldStream));
                context.Kick();
                return true;
            default:
                return false;
        }
    }
}
