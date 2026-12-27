using Engine.Common.Core;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;

namespace Engine.Client.Core.Game;

public partial class ClientGameLogic
{
    private readonly HashSet<ComponentTypeId> _unknownComponents = [];

    public void LoadLevel(string levelName, u64 worldSeed)
    {
        _scene.LoadLevel(levelName, worldSeed);
    }

    /// <summary>
    /// The newest cluster tick a received state is from (<see cref="Engine.Common.Core.Rpc.IWorldStream.ChunkLoad"/>); physics
    /// moves what arrives forward from there. Read with <see cref="NClientEcsWorld.Sync"/> held.
    /// </summary>
    public u64 LatestStateTick { get; private set; }

    /// <summary>Called under <see cref="NClientEcsWorld.Sync"/> when an existing entity becomes (or stops being) this client's own player.</summary>
    public event Action<EntityId>? OnOwnEntityChanged;

    /// <summary>See <see cref="Engine.Common.Core.Rpc.IWorldStream.OwnEntity"/>.</summary>
    public void HandleOwnEntity(NetEntId entity)
    {
        using var sync = World.Sync.EnterScope();
        if (World.OwnNetEntities.TryGetValue(entity.Server, out var previous) &&
            previous != entity && _networkToEcs.TryGetValue(previous, out var prevLocal))
        {
            World.OwnNetEntities.Remove(entity.Server);
            OnOwnEntityChanged?.Invoke(prevLocal);
        }

        if (entity.Entity == EntityId.Invalid)
        {
            World.OwnNetEntities.Remove(entity.Server);
            return;
        }

        World.OwnNetEntities[entity.Server] = entity;
        if (_networkToEcs.TryGetValue(entity, out var local))
            OnOwnEntityChanged?.Invoke(local);
    }

    /// <summary>See <see cref="Engine.Common.Core.Rpc.IWorldStream.ChunkLoad"/>.</summary>
    public void HandleChunkLoad(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<u8> components)
    {
        _logger.LogTrace("Chunk load received: {ChunkCoord} with {EntityCount} entities", coord, entities.Length);
        using var sync = World.Sync.EnterScope();
        LatestStateTick = Math.Max(LatestStateTick, tick);
        if (!GridCheck()) return;

        var chunk = Grid.GetChunkData(coord);
        using var _ = chunk.UseLock();
        // Sent whole although it is known, a chunk doesn't say where the ones that left went: maybe to another chunk
        // that has yet to add them.
        foreach (var id in chunk.Entities.ToArray())
            RemoveChunkEntity(chunk, id, UnknownChunkPatience);
        foreach (var id in entities)
            AddChunkEntity(chunk, AddEntity(id));
        ApplyComponents(coord, chunk, components);
    }

    /// <summary>See <see cref="Engine.Common.Core.Rpc.IWorldStream.ChunkUpdate"/>.</summary>
    public void HandleChunkUpdate(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> removed, ReadOnlySpan<NetEntId> moved,
        ReadOnlySpan<ChunkCoord> movedTo, ReadOnlySpan<NetEntId> added, ReadOnlySpan<u8> components)
    {
        using var sync = World.Sync.EnterScope();
        LatestStateTick = Math.Max(LatestStateTick, tick);
        if (!GridCheck()) return;
        if (!Grid.TryGetChunk(coord, out var chunk)) return;
        using var _ = chunk.UseLock();

        // Removals before additions: an entity bouncing between chunks within one tick must end up added, not
        // marked for deletion.
        foreach (var id in removed)
        {
            // One another server took over is gone only here: that server's chunk has it, or will.
            if (_networkToEcs.TryGetValue(Current(id), out var local))
                RemoveChunkEntity(chunk, local, _renamed.ContainsKey(id) ? MovedEntityPatience : 0);
        }

        if (movedTo.Length != moved.Length)
            _logger.LogError("Chunk {ChunkCoord} names {Targets} new chunks for {Moved} moved entities", coord,
                movedTo.Length, moved.Length);
        for (var i = 0; i < moved.Length; i++)
        {
            if (!_networkToEcs.TryGetValue(Current(moved[i]), out var local)) continue;
            var stays = _renamed.ContainsKey(moved[i]) || i < movedTo.Length && Grid.HasChunk(movedTo[i]);
            RemoveChunkEntity(chunk, local, stays ? MovedEntityPatience : UnknownChunkPatience);
        }

        foreach (var id in added)
            AddChunkEntity(chunk, AddEntity(id));
        ApplyComponents(coord, chunk, components);
    }

    /// <summary>See <see cref="Engine.Common.Core.Rpc.IWorldStream.Transferred"/>.</summary>
    public void HandleTransferred(ReadOnlySpan<NetEntId> from, ReadOnlySpan<NetEntId> to)
    {
        using var sync = World.Sync.EnterScope();
        for (var i = 0; i < Math.Min(from.Length, to.Length); i++)
        {
            if (!_renamed.TryAdd(from[i], (to[i], _time))) continue; // the other server said it first
            if (!_networkToEcs.Remove(from[i], out var local)) continue;
            if (!_networkToEcs.TryAdd(to[i], local))
            {
                TryDeleteEntity(local, from[i]);
                continue;
            }

            ref var state = ref World.NetState.Edit(local);
            state.Id = to[i];
            if (state.DeletedTick is null) continue;
            state.DeletedTick = null;
            state.GoneAt = _time + MovedEntityPatience;
        }
    }

    public void HandleChunkUnload(ChunkCoord coord)
    {
        _logger.LogTrace("Chunk unload received: {ChunkCoord}", coord);
        using var sync = World.Sync.EnterScope();
        if (!GridCheck()) return;
        if (Grid.TryDeleteChunk(coord, out var chunk))
        {
            using var _ = chunk.UseLock();
            foreach (var id in chunk.Entities.ToArray())
                RemoveChunkEntity(chunk, id);
        }
    }

    private void ApplyComponents(ChunkCoord coord, SpatialChunk chunk, ReadOnlySpan<u8> components)
    {
        using var trace = Instrumentation.NamedTrace("ApplyComponents");
        try
        {
            var unknown = EntityColumns.Read(components, World, chunk.Entities, ComponentSync.Clients,
                WireFrame.ForChunk(coord, Grid!.GridInfo));
            foreach (var type in unknown)
            {
                if (_unknownComponents.Add(type))
                    _logger.LogWarning("The server sends component type {Type}, which this client doesn't know", type);
            }
        }
        catch (InvalidDataException e)
        {
            _logger.LogError(e, "Could not apply the components of chunk {ChunkCoord}", coord);
        }
    }
}
