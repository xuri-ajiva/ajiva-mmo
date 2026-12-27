using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Client.Core.Game;
using Engine.Client.Renderer;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;

namespace Engine.Editor.Workspace;

/// <summary>
/// Lets time pass in a shadow world, as a server would: bodies fall and collide, volumes pull and blow, things with only
/// a velocity drift and spin, and the player can walk (<see cref="PlayerCamera.WalkKey"/>). It changes the world's
/// entities, so whoever ends it has to make them again from the document.
/// </summary>
/// <remarks>Level scripts and destructibles don't run: they need a server's systems.</remarks>
public sealed class PlaySession : IGravityGunTarget, IDisposable
{
    private const f32 StepTime = 1 / 60f;

    /// <summary>More than this at once is dropped, so a hitch doesn't cause the next one.</summary>
    private const f32 MaxFrameTime = 0.1f;

    /// <summary>Half the width of the ground that stands in for a level.</summary>
    private const f32 GroundHalfExtent = 4096;

    private readonly NClientEcsWorld _world;
    private readonly PlayerCamera? _camera;
    private readonly EcsPhysics _physics;
    private readonly BodyGrips _grips;
    private readonly List<EntityId> _discarded = [];
    private f32 _behind;

    /// <param name="level">What bodies collide with; null puts a flat ground under them.</param>
    public PlaySession(RenderWorld world, LevelColliderSet? level, ILogger logger)
    {
        _world = world.World;
        _camera = world.Camera as PlayerCamera;
        using var sync = _world.Sync.EnterScope();
        _world.DeletedBodies.Clear(); // of a session before this one
        _physics = new EcsPhysics(_world, _world.DeletedBodies, logger);
        _grips = new BodyGrips(_world);
        _physics.SyncIn();
        if (level is not null) _physics.SetStaticWorld(level.Colliders, level.Volumes, level.Matrix);
        else _physics.SetStaticWorld([GroundUnderBodies()]);
        if (_camera is not null) _camera.CanWalk = true;
        world.Emitters.Restart();
    }

    public bool Paused { get; set; }

    /// <summary>Seconds that passed in the world.</summary>
    public f64 Time { get; private set; }

    public (i32 Bodies, i32 Awake) Counts => (_physics.Physics.BodyCount, _physics.Physics.AwakeCount);

    public void Update(f32 deltaTime)
    {
        if (Paused) return;
        deltaTime = MathF.Min(deltaTime, MaxFrameTime);
        _behind += deltaTime;
        using var sync = _world.Sync.EnterScope();
        for (; _behind >= StepTime; _behind -= StepTime) Step();
        if (_camera?.Player is { Exists: true } player) player.Step(_physics.Physics, deltaTime);
    }

    private void Step()
    {
        _grips.Step(StepTime);
        Drift();
        _physics.StepAll(StepTime);
        foreach (var body in _physics.Physics.Discarded)
            if (_physics.TryGetEntity(body, out var entity)) _discarded.Add(entity);
        foreach (var entity in _discarded) _world.DeleteEntity(entity);
        _discarded.Clear();
        Time += StepTime;
    }

    /// <summary>Entities with a velocity and no body, as the server's FreeMotionSystem moves them.</summary>
    private void Drift()
    {
        var velocities = _world.Store<Velocity>();
        foreach (var entity in _world.Query(velocities, _world.Position, _world.Rotation).Without(_world.Store<RigidBody>()))
        {
            var velocity = velocities.Get(entity);
            if (velocity.Linear != Vector3.Zero) _world.Position.Edit(entity).Value += velocity.Linear * StepTime;
            if (velocity.Angular == Vector3.Zero) continue;
            var turn = velocity.Angular * StepTime;
            ref var rotation = ref _world.Rotation.Edit(entity);
            rotation.Value = Quaternion.Normalize(Quaternion.Concatenate(rotation.Value,
                Quaternion.CreateFromYawPitchRoll(turn.Y, turn.X, turn.Z)));
        }
    }

    private StaticCollider GroundUnderBodies()
    {
        var bodies = _world.Store<PhysicsBody>();
        var top = 0f;
        foreach (var entity in _world.Query(bodies))
            top = MathF.Min(top, _physics.Physics.Get(bodies.Get(entity).Body).Bounds.Min.Y);
        return new StaticCollider(ConvexHull.Box(new Vector3(GroundHalfExtent, 1, GroundHalfExtent)),
            new RigidTransform(new Vector3(0, top - 1, 0), Quaternion.Identity), SurfaceMaterials.Get(SurfaceMaterial.Stone),
            "ground");
    }

    public (EntityId Entity, Vector3 Point)? Find(Vector3 origin, Vector3 direction, f32 reach)
    {
        using var sync = _world.Sync.EnterScope();
        return _physics.Physics.RayCast(origin, direction, reach) is { } hit &&
               _physics.TryGetEntity(hit.Body, out var entity) && _grips.CanMove(entity)
            ? (entity, hit.Point)
            : null;
    }

    public Vector3? PositionOf(EntityId entity)
    {
        using var sync = _world.Sync.EnterScope();
        return _world.Position.TryGet(entity, out var position) ? position.Value : null;
    }

    public void Hold(EntityId entity, Vector3 at)
    {
        using var sync = _world.Sync.EnterScope();
        _grips.Hold(entity, at);
    }

    public void Release(EntityId entity)
    {
        using var sync = _world.Sync.EnterScope();
        _grips.Release(entity);
    }

    public void Throw(EntityId entity, Vector3 velocity)
    {
        using var sync = _world.Sync.EnterScope();
        _grips.Throw(entity, velocity);
    }

    public void Dispose()
    {
        if (_camera is not null) _camera.CanWalk = false;
    }
}
