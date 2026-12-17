using Common.Ecs;
using Interception;

namespace Common.SpacialPartitioning;

/// <summary>
/// What a client needs to catch up with a chunk. Reusable, and only reads the world and the chunk, so several threads
/// can each build their own while nothing changes them.
/// </summary>
[ExcludeFromInterception]
public sealed class ChunkUpdate
{
    /// <summary>Stands for a chunk the client doesn't have; real versions start at 1.</summary>
    public const u32 NothingSeen = 0;

    /// <summary>Members that left; apply before <see cref="Added"/>.</summary>
    public List<EntityId> Removed { get; } = [];

    /// <summary>New members, which go to the end.</summary>
    public List<EntityId> Added { get; } = [];

    /// <summary><see cref="EntityColumns"/> for the chunk's members.</summary>
    public List<u8> Components { get; } = [];

    /// <param name="seen">
    /// The version the client has, or <see cref="NothingSeen"/> for everything. The chunk must still remember it
    /// (<see cref="SpatialChunk.RemembersSince"/>).
    /// </param>
    public void Build(EcsWorld world, SpacialGridInfo grid, ChunkCoord coord, SpatialChunk chunk, u32 seen)
    {
        Removed.Clear();
        Added.Clear();
        Components.Clear();
        var known = chunk.MembersSince(seen);
        Added.AddRange(chunk.Entities[known..]);
        if (seen != NothingSeen) chunk.CollectLeft(seen, Removed);
        EntityColumns.WriteChanges(Components, world, chunk.Entities, known, seen, ComponentSync.Clients,
            WireFrame.ForChunk(coord, grid));
    }
}
