using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;

namespace Engine.Server.GameServer;

/// <summary>Where an entity is in the <see cref="SpacialGrid"/>. Derived from its position, so it never travels.</summary>
[EcsComponent(Scope = ComponentScope.Server, Storage = ComponentStorage.Dense)]
public partial struct SpacialData
{
    public ChunkCoord CurrentChunk;
}
