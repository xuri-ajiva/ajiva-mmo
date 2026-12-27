using Engine.Common.Core.Ecs;
using System.Numerics;
using Engine.Common.Core.SpacialPartitioning;

namespace Engine.Client.Renderer.ClientCommon;

/// <summary>What this client knows of the servers' worlds.</summary>
public class NClientEcsWorld : EcsWorld
{
    public NClientEcsWorld() : base(EcsSide.Client)
    {
        NetState = Dense<NetState>();
        Position = Dense<Position>();
        Rotation = Dense<Rotation>();
        Scale = Dense<Scale>();
        Renderable = Dense<Renderable>();
        PointLight = Sparse<PointLight>();
        Animator = Sparse<Animator>();
        Emitter = Sparse<Emitter>();
        PredictedPosition = Sparse<PredictedPosition>();
    }

    public DenseStore<NetState> NetState { get; }
    public DenseStore<Position> Position { get; }
    public DenseStore<Rotation> Rotation { get; }
    public DenseStore<Scale> Scale { get; }
    public DenseStore<Renderable> Renderable { get; }
    public SparseStore<PointLight> PointLight { get; }
    public SparseStore<Animator> Animator { get; }
    public SparseStore<Emitter> Emitter { get; }
    public SparseStore<PredictedPosition> PredictedPosition { get; }
    public SpacialGrid? Grid { get; private set; }

    /// <summary>This client's own player entity per server, reported via <c>IWorldStream.OwnEntity</c>.</summary>
    public Dictionary<ServerId, NetEntId> OwnNetEntities { get; } = [];

    /// <summary>Whether <paramref name="entity"/> is this client's own server-replicated player capsule.</summary>
    public bool IsOwnEntity(EntityId entity) =>
        NetState.TryGet(entity, out var state) &&
        OwnNetEntities.TryGetValue(state.Id.Server, out var own) &&
        own == state.Id;

    /// <summary>
    /// Held by whoever reads or changes the entities: network updates arrive on the update thread, while drawing and the
    /// editor run on the render thread.
    /// </summary>
    public Lock Sync { get; } = new();

    /// <summary>Where the entity is drawn. False without a <see cref="Position"/>; rotation and scale are optional.</summary>
    public bool TryGetPlacement(EntityId id, out Placement placement)
    {
        if (!Position.TryGet(id, out var position))
        {
            placement = default;
            return false;
        }

        placement = new Placement(PredictedPosition.TryGet(id, out var predicted) ? predicted.Value : position.Value,
            Rotation.TryGet(id, out var rotation) ? rotation.Value : Quaternion.Identity,
            Scale.TryGet(id, out var scale) ? scale.Value : Vector3.One, position.Level);
        return true;
    }

    public override void ClearAllEntities()
    {
        base.ClearAllEntities();
        OwnNetEntities.Clear();
        Grid = null;
    }

    public void InitGrid(SpacialGridInfo gridInfo)
    {
        Grid = new SpacialGrid(gridInfo);
    }
}

public readonly record struct Placement(Vector3 Position, Quaternion Rotation, Vector3 Scale, i32 Level);
