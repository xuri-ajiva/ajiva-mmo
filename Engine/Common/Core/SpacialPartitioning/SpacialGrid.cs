using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Interception;
using MemoryPack;

namespace Engine.Common.Core.SpacialPartitioning;

[ExcludeFromInterception]
[MemoryPackable]
public readonly partial record struct SpacialGridInfo(ChunkCoord ChunkSize);

public class SpacialGrid(SpacialGridInfo spacialGridInfo)
{
    public SpacialGridInfo GridInfo { get; } = spacialGridInfo;
    private readonly ConcurrentDictionary<ChunkCoord, SpatialChunk> _chunks = new();

    [ExcludeFromInterception]
    public ChunkCoord GetChunkCoord(Vector3 position, i32 level)
    {
        var x = (i32)Math.Floor(position.X / GridInfo.ChunkSize.X);
        var y = (i32)Math.Floor(position.Y / GridInfo.ChunkSize.Y);
        var z = (i32)Math.Floor(position.Z / GridInfo.ChunkSize.Z);
        return new ChunkCoord(x, y, z, level);
    }

    public ConcurrentDictionary<ChunkCoord, SpatialChunk> Chunks => _chunks;

    public SpatialChunk GetChunkData(ChunkCoord chunkCoord) =>
        _chunks.GetOrAdd(chunkCoord, static _ => new SpatialChunk());

    public bool HasChunk(ChunkCoord chunkCoord) => _chunks.ContainsKey(chunkCoord);

    public bool TryDeleteChunk(ChunkCoord chunkCoord, [MaybeNullWhen(false)] out SpatialChunk value) =>
        _chunks.TryRemove(chunkCoord, out value);

    public bool TryGetChunk(ChunkCoord chunkCoord, [MaybeNullWhen(false)] out SpatialChunk chunk) =>
        _chunks.TryGetValue(chunkCoord, out chunk);

    /// <param name="version">See <see cref="SpatialChunk.Add"/>.</param>
    public void MoveEntity(EntityId entityId, ChunkCoord oldCoord, ChunkCoord newCoord, u32 version)
    {
        if (oldCoord == newCoord) return;
        if (_chunks.TryGetValue(oldCoord, out var oldChunk)) oldChunk.Remove(entityId, version);
        GetChunkData(newCoord).Add(entityId, version);
    }
}
