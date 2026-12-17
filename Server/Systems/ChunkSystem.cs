using System.Diagnostics;
using System.Numerics;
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
/// Handles chunk loading/unloading and visibility updates for players
/// </summary>
public class ChunkSystem(
    ILogger<ChunkSystem> logger,
    NServerEcs world,
    GameServerInstanceConfig config,
    ServerMetrics metrics,
    RpcSystemRegistry registry)
    : IServerSystem
{
    private ServerId _serverId = ServerId.Invalid;

    private NetworkSystem _networkSystem = null!;

    // Chunk visibility settings
    private const i32 MaxSendRangeChunks = 16;
    private const i32 MinSendRangeChunks = 4;
    private i32 _currentSendRangeChunks = MinSendRangeChunks;
    private i32 _rangeStep;
    private const i32 MaxRangeSteps = 100;

    // Reused every tick; only touched under the world lock.
    private readonly List<ConnectionContext> _visiblePlayers = [];
    private readonly List<(ConnectionContext Context, ChunkCoord Chunk)> _playerChunks = [];
    private readonly List<NetEntId> _entityIds = [];
    private readonly List<Renderable> _renderables = [];
    private readonly ChunkUpdateBuffer _delta = new();
    private readonly ChunkUpdateBuffer _baseline = new();

    /// <summary>Players that already see the chunk get the delta, players that just loaded it get the baseline.</summary>
    private readonly LinkMulticast<IWorldStream> _deltaRecipients = new(registry);
    private readonly LinkMulticast<IWorldStream> _baselineRecipients = new(registry);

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

        // Update spatial partitioning for moved entities
        using (Instrumentation.NamedTrace("SpatialPartitioning"))
            world.DoLocked(UpdateSpatialPartitioning);

        // Update player visibility based on spatial chunks
        using (Instrumentation.NamedTrace("PlayerVisibility"))
            world.DoLocked(UpdateAllPlayerVisibility);

        // Send chunk updates for dirty chunks
        using (Instrumentation.NamedTrace("ChunkUpdates"))
            world.DoLocked(SendChunkUpdates);
    }

    [TraceInterception]
    public void UpdateSpatialPartitioning()
    {
        // Check all entities with position and spatial data for movement
        foreach (var kv in world.Position)
        {
            if (!world.Spacial.TryGet(kv.Key, out var spacialData)) continue;

            var currentChunk = world.Grid.GetChunkCoord(kv.Value.Value, kv.Value.Level);

            if (currentChunk.Equals(spacialData.CurrentChunk)) continue;

            spacialData.PreviousChunk = spacialData.CurrentChunk;
            spacialData.CurrentChunk = currentChunk;
            world.Grid.MoveEntity(kv.Key, spacialData.PreviousChunk, spacialData.CurrentChunk);
            world.Spacial.Update(kv.Key) = spacialData;
        }
    }

    private void UpdateSendRange()
    {
        var t = (f32)_rangeStep / MaxRangeSteps; // 0..1
        _currentSendRangeChunks = (i32)(MinSendRangeChunks + t * (MaxSendRangeChunks - MinSendRangeChunks));
        _rangeStep = (_rangeStep + 1) % (MaxRangeSteps + 1);
    }


    [TraceInterception]
    public void UpdateAllPlayerVisibility()
    {
        foreach (var context in _networkSystem._connectionContexts.Values)
            UnloadPlayerChunks(context);
        MarkChunksToLoad();
    }

    /// <summary>
    /// Chunks only go out while dirty, so a chunk where nothing moves would never load for a player who comes into
    /// range. Marking it dirty lets <see cref="SendChunkUpdates"/> load it for that player.
    /// </summary>
    // PROTOTYPE: checks every chunk against every player each tick. A real version checks only the chunks that came
    // into a player's range since the last tick.
    private void MarkChunksToLoad()
    {
        _playerChunks.Clear();
        foreach (var context in _networkSystem._connectionContexts.Values)
            _playerChunks.Add((context, world.Grid.GetChunkCoord(context.Position.Value, context.Position.Level)));
        if (_playerChunks.Count == 0) return;

        foreach (var (coord, chunk) in world.Grid.Chunks)
        {
            if (chunk.IsDirty || chunk.Entities.Count == 0) continue;
            foreach (var (context, playerChunk) in _playerChunks)
            {
                if (playerChunk.PosDistanceTo(coord) > _currentSendRangeChunks || context.LoadedChunks.Contains(coord))
                    continue;
                chunk.MarkDirty();
                break;
            }
        }
    }

    [TraceInterception]
    public void UnloadPlayerChunks(ConnectionContext context)
    {
        var playerPosition = context.Position;
        var playerChunk = world.Grid.GetChunkCoord(playerPosition.Value, playerPosition.Level);
        context.LoadedChunks.RemoveWhere(coord =>
        {
            if (coord.PosDistanceTo(playerChunk) <= MaxSendRangeChunks) return false;
            SendUnloadChunk(context, coord);
            return true;
        });
    }

    [TraceInterception]
    public void SendUnloadChunk(ConnectionContext context, ChunkCoord chunkCoord)
    {
        try
        {
            context.World.ChunkUnload(chunkCoord);
        }
        catch (RpcException e) when (HandleSendFailure(context, e))
        {
        }
    }

    public void SendLoadChunk(ConnectionContext context, ChunkCoord chunkCoord)
    {
        var chunk = world.Grid.GetChunkData(chunkCoord);
        _entityIds.Clear();
        _renderables.Clear();
        using (chunk.UseLock())
        {
            foreach (var entity in chunk.Entities)
            {
                _entityIds.Add(new NetEntId(_serverId, entity));
                _renderables.Add(RenderableOf(entity));
            }
        }

        try
        {
            context.World.ChunkLoad(chunkCoord, CollectionsMarshal.AsSpan(_entityIds),
                CollectionsMarshal.AsSpan(_renderables));
        }
        catch (RpcException e) when (HandleSendFailure(context, e))
        {
        }
    }

    private void SendChunkUpdates()
    {
        // Get all dirty chunks from the spatial grid
        var dirtyChunks = world.Grid.GetDirtyChunks().ToList();

        if (dirtyChunks.Count == 0) return;
        i64 sent = 0, sentBytes = 0;
        foreach (var (chunkCoord, chunk) in dirtyChunks)
        {
            //if (chunk.Entities.Count == 0) continue; we still need to delta removed entities
            if (chunk.Entities.Count == 0 &&
                !world.Grid.TryGetDeltaInfo(chunkCoord, out _, out _)) continue;
            _visiblePlayers.Clear();
            foreach (var context in _networkSystem._connectionContexts.Values)
            {
                var playerChunk = world.Grid.GetChunkCoord(context.Position.Value, context.Position.Level);
                var chunkDistance = playerChunk.PosDistanceTo(chunkCoord);
                if (chunkDistance <= _currentSendRangeChunks)
                    _visiblePlayers.Add(context);
            }

            if (_visiblePlayers.Count == 0) continue;

            // Built even without delta recipients: building it clears the chunk's dirty rotations and scales.
            BuildChunkUpdate(_delta, chunkCoord, chunk, fullState: false);

            _deltaRecipients.Targets.Clear();
            _baselineRecipients.Targets.Clear();
            foreach (var context in _visiblePlayers)
            {
                if (context.LoadedChunks.Add(chunkCoord))
                {
                    // On the same stream as the update, so the client has the membership before the baseline.
                    SendLoadChunk(context, chunkCoord);
                    _baselineRecipients.Targets.Add(context.Connection);
                }
                else
                {
                    _deltaRecipients.Targets.Add(context.Connection);
                }
            }

            if (_baselineRecipients.Targets.Count > 0)
            {
                BuildChunkUpdate(_baseline, chunkCoord, chunk, fullState: true);
                var reached = SendChunkUpdate(_baselineRecipients, _baseline, chunkCoord);
                (sent, sentBytes) = (sent + reached, sentBytes + reached * _baseline.DataBytes);
            }

            if (_deltaRecipients.Targets.Count > 0)
            {
                var reached = SendChunkUpdate(_deltaRecipients, _delta, chunkCoord);
                (sent, sentBytes) = (sent + reached, sentBytes + reached * _delta.DataBytes);
            }
        }

        metrics.ChunkUpdatesSent(sent, sentBytes);

        // Clear dirty flags after sending updates
        world.Grid.ClearDirtyFlags();
    }

    /// <summary>Sends <paramref name="update"/> to every target of <paramref name="recipients"/>; returns how many it reached.</summary>
    private i64 SendChunkUpdate(LinkMulticast<IWorldStream> recipients, ChunkUpdateBuffer update, ChunkCoord chunkCoord)
    {
        update.SendTo(recipients.Proxy, chunkCoord);
        foreach (var (target, error) in recipients.Failures)
        {
            if (_networkSystem._connectionContexts.TryGetValue((LinkServerConnection)target, out var context) &&
                HandleSendFailure(context, error))
                continue;
            logger.LogError(error, "Could not send the update of chunk {Chunk} to {Client}", chunkCoord, target);
        }

        return recipients.Targets.Count - recipients.Failures.Count;
    }

    private void BuildChunkUpdate(ChunkUpdateBuffer update, ChunkCoord chunkCoord, SpatialChunk chunk, bool fullState)
    {
        update.Clear();
        if (!fullState && world.Grid.TryGetDeltaInfo(chunkCoord, out var added, out var removed))
        {
            foreach (var entity in added ?? [])
            {
                update.Added.Add(new NetEntId(_serverId, entity));
                update.AddedRenderables.Add(RenderableOf(entity));
            }
            foreach (var entity in removed ?? [])
                update.Removed.Add(new NetEntId(_serverId, entity));
        }

        using var _ = chunk.UseLock();
        if (chunk.Entities.Count > u16.MaxValue)
            throw new InvalidOperationException(
                $"Chunk {chunkCoord} has {chunk.Entities.Count} entities; a chunk update indexes at most {u16.MaxValue}.");
        u16 i = 0;
        foreach (var entityId in chunk.Entities)
        {
            if (!world.Position.TryGet(entityId, out var position))
                position = default;

            update.Positions.Add(PositionChunkData.QuantizeFor(chunkCoord, world.Grid.GridInfo, position.Value));

            if (fullState || world.Rotation.IsDirty(entityId))
            {
                var rotation = world.Rotation.Get(entityId);
                update.Rotations.Add(RotationChunkData.Quantize(rotation.Value));
                update.RotationIndices.Add(i);
                world.Rotation.ClearDirty(entityId);
            }

            if (fullState || world.Scale.IsDirty(entityId))
            {
                var scale = world.Scale.Get(entityId);
                update.Scales.Add(new ScaleChunkData(scale.Value));
                update.ScaleIndices.Add(i);
                world.Scale.ClearDirty(entityId);
            }

            i++;
        }
    }

    private Renderable RenderableOf(EntityId entity) =>
        world.Renderable.TryGet(entity, out var renderable) ? renderable : default;

    public void RemovePlayerFromChunks(ConnectionContext context)
    {
        // TODO rework this

        var playerEntity = context.PrimaryEntity;
        context.LoadedChunks.Clear();
        if (playerEntity == EntityId.Invalid) return;

        var position = world.Position.Has(playerEntity) ? world.Position.Get(playerEntity) : new Position();

        // Notify other players in range
        SendDestroyedToPlayersInRange(position.Value, position.Level, new NetEntId(_serverId, playerEntity));

        context.PrimaryEntity = EntityId.Invalid;
        world.DeleteEntity(playerEntity);
    }

    private void SendDestroyedToPlayersInRange(Vector3 position, i32 level, NetEntId entity)
    {
        // Calculate which chunk this position is in
        var chunkCoord = world.Grid.GetChunkCoord(position, level);

        foreach (var context in _networkSystem._connectionContexts.Values)
        {
            var playerPosition = context.Position;
            var playerChunk = world.Grid.GetChunkCoord(playerPosition.Value, playerPosition.Level);
            if (playerChunk.PosDistanceTo(chunkCoord) > MaxSendRangeChunks) continue;
            try
            {
                context.World.EntityDestroyed(entity);
            }
            catch (RpcException e) when (HandleSendFailure(context, e))
            {
            }
        }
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

    /// <summary>The arguments of one <see cref="IWorldStream.ChunkUpdate"/> call, reused across chunks and ticks.</summary>
    [ExcludeFromInterception]
    private sealed class ChunkUpdateBuffer
    {
        public readonly List<NetEntId> Added = [];
        public readonly List<Renderable> AddedRenderables = [];
        public readonly List<NetEntId> Removed = [];
        public readonly List<PositionChunkData> Positions = [];
        public readonly List<RotationChunkData> Rotations = [];
        public readonly List<u16> RotationIndices = [];
        public readonly List<ScaleChunkData> Scales = [];
        public readonly List<u16> ScaleIndices = [];

        public void Clear()
        {
            Added.Clear();
            AddedRenderables.Clear();
            Removed.Clear();
            Positions.Clear();
            Rotations.Clear();
            RotationIndices.Clear();
            Scales.Clear();
            ScaleIndices.Clear();
        }

        public i64 DataBytes =>
            (i64)(Added.Count + Removed.Count) * Unsafe.SizeOf<NetEntId>() +
            (i64)AddedRenderables.Count * Unsafe.SizeOf<Renderable>() +
            (i64)Positions.Count * Unsafe.SizeOf<PositionChunkData>() +
            (i64)Rotations.Count * Unsafe.SizeOf<RotationChunkData>() + (i64)RotationIndices.Count * sizeof(u16) +
            (i64)Scales.Count * Unsafe.SizeOf<ScaleChunkData>() + (i64)ScaleIndices.Count * sizeof(u16);

        public void SendTo(IWorldStream world, ChunkCoord coord) => world.ChunkUpdate(coord,
            CollectionsMarshal.AsSpan(Added), CollectionsMarshal.AsSpan(AddedRenderables),
            CollectionsMarshal.AsSpan(Removed),
            CollectionsMarshal.AsSpan(Positions),
            CollectionsMarshal.AsSpan(Rotations), CollectionsMarshal.AsSpan(RotationIndices),
            CollectionsMarshal.AsSpan(Scales), CollectionsMarshal.AsSpan(ScaleIndices));
    }
}
