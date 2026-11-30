using Common;
using Common.Ecs;
using Common.Networking;
using Common.SpacialPartitioning;

namespace Client.Game;

public partial class ClientGameLogic
{
    public void HandleEntityDestroyed(NetEntId id)
    {
        _logger.LogTrace("Entity destroyed: {EntityId}", id);
        if (!_networkToEcs.TryGetValue(id, out var entity))
            return;
        if (TryMarkEntityForDeletion(entity, id))
            IncrementRenderVersion();
    }

    public void LoadLevel(string levelName)
    {
        _scene.LoadLevel(levelName);
    }

    /// <summary>See <see cref="Common.Rpc.IWorldStream.ChunkUpdate"/> for what each span holds.</summary>
    public void HandleChunkUpdate(ChunkCoord coord,
        ReadOnlySpan<NetEntId> added, ReadOnlySpan<NetEntId> removed,
        ReadOnlySpan<PositionChunkData> positions,
        ReadOnlySpan<RotationChunkData> rotations, ReadOnlySpan<u8> rotationIndices,
        ReadOnlySpan<ScaleChunkData> scales, ReadOnlySpan<u8> scaleIndices)
    {
        if (!GridCheck()) return;
        if (!Grid.TryGetChunk(coord, out var chunk)) return;
        using var _ = chunk.UseLock();

        // Removals before additions: an entity bouncing between chunks within one tick must end up added, not
        // marked for deletion.
        foreach (var entId in removed)
        {
            SpecialEntity(entId, "Removed in ChunkUpdate");
            if (!_networkToEcs.TryGetValue(entId, out var local)) continue;
            RemoveChunkEntity(chunk, local);
        }

        foreach (var netEntId in added)
        {
            SpecialEntity(netEntId, "Added in ChunkUpdate");
            if (!TryResurrectEntity(netEntId, out var id))
                id = CreateEntity(netEntId, 1);
            AddChunkEntity(chunk, id);
        }

        using (Instrumentation.NamedTrace("PositionChunkData"))
        {
            var count = Math.Min(chunk.Entities.Count, positions.Length);
            for (var i = 0; i < count; i++)
            {
                var id = chunk.Entities[i];
                if (!World.Transform.Has(id)) continue;
                var position = positions[i].Restore(coord, Grid.GridInfo);
                World.Transform.Update(id).Position = position;
                World.Position.Update(id).Value = position;
            }
        }

        using (Instrumentation.NamedTrace("RotationChunkData"))
        {
            for (var i = 0; i < rotations.Length && i < rotationIndices.Length; i++)
            {
                if (rotationIndices[i] >= chunk.Entities.Count) break;
                var id = chunk.Entities[rotationIndices[i]];
                if (!World.Transform.Has(id)) continue;
                var rotation = rotations[i].Restore();
                World.Transform.Update(id).Rotation = rotation;
                World.Rotation.Update(id).Value = rotation;
            }
        }

        using (Instrumentation.NamedTrace("ScaleChunkData"))
        {
            for (var i = 0; i < scales.Length && i < scaleIndices.Length; i++)
            {
                if (scaleIndices[i] >= chunk.Entities.Count) break;
                var id = chunk.Entities[scaleIndices[i]];
                if (!World.Transform.Has(id)) continue;
                var scale = scales[i].Value;
                World.Transform.Update(id).Scale = scale;
                World.Scale.Update(id).Value = scale;
            }
        }

        chunk.MarkDirty();
    }

    public void HandleChunkUnload(ChunkCoord coord)
    {
        _logger.LogTrace("Chunk unload received: {ChunkCoord}", coord);
        if (!GridCheck()) return;
        if (Grid.TryDeleteChunk(coord, out var chunk))
        {
            using var _ = chunk.UseLock();
            foreach (var id in chunk.Entities.ToArray())
                RemoveChunkEntity(chunk, id);
        }
    }

    public void HandleChunkLoad(ChunkCoord coord, ReadOnlySpan<NetEntId> entities)
    {
        _logger.LogTrace("Chunk load received: {ChunkCoord} with {EntityCount} entities", coord, entities.Length);
        if (!GridCheck()) return;

        var chunk = Grid.GetChunkData(coord);
        using var _ = chunk.UseLock();
        foreach (var id in chunk.Entities.ToArray())
            RemoveChunkEntity(chunk, id);

        foreach (var netEntId in entities)
        {
            if (!TryResurrectEntity(netEntId, out var id))
                id = CreateEntity(netEntId, 1);
            AddChunkEntity(chunk, id);
        }

        chunk.MarkDirty();
    }
}
