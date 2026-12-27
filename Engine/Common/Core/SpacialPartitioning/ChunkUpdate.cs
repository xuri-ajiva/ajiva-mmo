using Engine.Common.Core.Ecs;
using Engine.Interception;

namespace Engine.Common.Core.SpacialPartitioning;

/// <summary>
/// What a client needs to catch up with a chunk. Reusable, and only reads the world and the chunk, so several threads
/// can each build their own while nothing changes them.
/// </summary>
[ExcludeFromInterception]
public sealed class ChunkUpdate
{
    /// <summary>Stands for a chunk the client doesn't have; real versions start at 1.</summary>
    public const u32 NothingSeen = 0;

    private readonly List<EntityId> _left = [];

    /// <summary>Members that don't exist any more; apply before <see cref="Added"/>.</summary>
    public List<EntityId> Removed { get; } = [];

    /// <summary>Members that went to another chunk; apply before <see cref="Added"/>.</summary>
    public List<EntityId> Moved { get; } = [];

    /// <summary>The chunk each of <see cref="Moved"/> is in now.</summary>
    public List<ChunkCoord> MovedTo { get; } = [];

    /// <summary>New members, which go to the end.</summary>
    public List<EntityId> Added { get; } = [];

    /// <summary><see cref="EntityColumns"/> for the chunk's members.</summary>
    public List<u8> Components { get; } = [];

    /// <param name="seen">
    /// The version the client has, or <see cref="NothingSeen"/> for everything. The chunk must still remember it
    /// (<see cref="SpatialChunk.RemembersSince"/>).
    /// </param>
    /// <param name="chunkOf">The chunk an entity that exists is in now. Keep it in a field: it is called per move.</param>
    public void Build(EcsWorld world, SpacialGridInfo grid, ChunkCoord coord, SpatialChunk chunk, u32 seen,
        Func<EntityId, ChunkCoord> chunkOf)
    {
        _left.Clear();
        Removed.Clear();
        Moved.Clear();
        MovedTo.Clear();
        Added.Clear();
        Components.Clear();
        var known = chunk.MembersSince(seen);
        Added.AddRange(chunk.Entities[known..]);
        if (seen != NothingSeen) chunk.CollectLeft(seen, _left);
        foreach (var entity in _left)
        {
            if (!world.IsAlive(entity))
            {
                Removed.Add(entity);
                continue;
            }

            Moved.Add(entity);
            MovedTo.Add(chunkOf(entity));
        }
        EntityColumns.WriteChanges(Components, world, chunk.Entities, known, seen, ComponentSync.Clients,
            WireFrame.ForChunk(coord, grid));
    }
}
