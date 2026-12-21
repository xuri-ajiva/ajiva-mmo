using Common;
using Common.Ecs;
using Common.SpacialPartitioning;

namespace Client.Game;

public partial class ClientGameLogic
{
    private readonly HashSet<ComponentTypeId> _unknownComponents = [];

    public void LoadLevel(string levelName)
    {
        _scene.LoadLevel(levelName);
    }

    /// <summary>
    /// The newest cluster tick a received state is from (<see cref="Common.Rpc.IWorldStream.ChunkLoad"/>); physics
    /// moves what arrives forward from there. Read with <see cref="NClientEcsWorld.Sync"/> held.
    /// </summary>
    public u64 LatestStateTick { get; private set; }

    /// <summary>See <see cref="Common.Rpc.IWorldStream.ChunkLoad"/>.</summary>
    public void HandleChunkLoad(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<u8> components)
    {
        _logger.LogTrace("Chunk load received: {ChunkCoord} with {EntityCount} entities", coord, entities.Length);
        using var sync = World.Sync.EnterScope();
        LatestStateTick = Math.Max(LatestStateTick, tick);
        if (!GridCheck()) return;

        var chunk = Grid.GetChunkData(coord);
        using var _ = chunk.UseLock();
        foreach (var id in chunk.Entities.ToArray())
            RemoveChunkEntity(chunk, id);
        foreach (var id in entities)
            AddChunkEntity(chunk, AddEntity(id));
        ApplyComponents(coord, chunk, components);
    }

    /// <summary>See <see cref="Common.Rpc.IWorldStream.ChunkUpdate"/>.</summary>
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
            if (_networkToEcs.TryGetValue(id, out var local))
                RemoveChunkEntity(chunk, local);
        }

        if (movedTo.Length != moved.Length)
            _logger.LogError("Chunk {ChunkCoord} names {Targets} new chunks for {Moved} moved entities", coord,
                movedTo.Length, moved.Length);
        for (var i = 0; i < moved.Length; i++)
        {
            if (!_networkToEcs.TryGetValue(moved[i], out var local)) continue;
            // A chunk this client doesn't have will never add it: it left the view.
            var stays = i < movedTo.Length && Grid.HasChunk(movedTo[i]);
            RemoveChunkEntity(chunk, local, moved: stays);
        }

        foreach (var id in added)
            AddChunkEntity(chunk, AddEntity(id));
        ApplyComponents(coord, chunk, components);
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
