using System.Numerics;
using Common.Ecs;
using Common.Physics;
using Common.SpacialPartitioning;

namespace Server;

/// <summary>Where an entity is in the <see cref="SpacialGrid"/>. Derived from its position, so it never travels.</summary>
[EcsComponent(Scope = ComponentScope.Server, Storage = ComponentStorage.Dense)]
public partial struct SpacialData
{
    public ChunkCoord CurrentChunk;
}
