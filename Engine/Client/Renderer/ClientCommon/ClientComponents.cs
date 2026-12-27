using Engine.Common.Core.Ecs;
using System.Numerics;
using Engine.Common.Core.SpacialPartitioning;

namespace Engine.Client.Renderer.ClientCommon;

/// <summary>
/// Where this client shows an entity that it moves itself, such as its own player before the server has answered. It is
/// drawn exactly there, so whoever sets it does so for every frame. <see cref="Position"/> stays the server's.
/// </summary>
[EcsComponent(Scope = ComponentScope.Client)]
public partial struct PredictedPosition
{
    public Vector3 Value;
}

/// <summary>On every entity that a server sent.</summary>
[EcsComponent(Scope = ComponentScope.Client, Storage = ComponentStorage.Dense)]
public partial struct NetState
{
    public NetEntId Id;
    public u64? DeletedTick;
    public u64 CreatedTick;

    /// <summary>It left its last chunk for one that hasn't arrived yet: when to stop waiting, in client seconds.</summary>
    public f64? GoneAt;

    public SpatialChunk? GhostChunk;
}
