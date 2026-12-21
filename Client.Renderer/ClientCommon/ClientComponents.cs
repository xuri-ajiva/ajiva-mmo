using System.Numerics;
using Common.SpacialPartitioning;

namespace Common.Ecs;

[EcsComponent(Scope = ComponentScope.Client)]
public partial struct PredictedPosition
{
    public Vector3 Value;
    public f32 Confidence;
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
