using System.Numerics;
using Common;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using Common.Systems;
using Interception;
using Server.Common.Config;
using Server.Common.Core;
using Server.Core;

namespace Server.Systems;

/// <summary>
/// Runs a <see cref="PhysicsWorld"/> for the entities with a <see cref="RigidBody"/>, and keeps it and the ECS in step.
/// </summary>
/// <remarks>
/// <para>Each tick, under the world lock: destroy the bodies of deleted entities; create, rebuild or destroy bodies
/// whose <see cref="RigidBody"/> changed; apply edits that others made to a body's position, rotation or velocity;
/// step; then write position, rotation and velocity of awake bodies, and once more of bodies that fell asleep.
/// Sleeping and static bodies cost nothing per tick and send nothing.</para>
/// <para>The static world is the level's collision geometry near the worker's region (<see cref="ServerConfiguration.Level"/>),
/// loaded from the asset server in the background. Until it is there, or without a level, a flat ground stands in.</para>
/// <para>Physics' own writes and edits by others carry the same world versions, so an edit is told apart by its value:
/// a changed component whose value is not what physics wrote last is someone else's.</para>
/// <para>PROTOTYPE: one physics world for all of <see cref="Position.Level"/>, so bodies on different levels collide;
/// a world per level comes when levels are used for that.</para>
/// </remarks>
[ExcludeFromInterception]
public sealed class PhysicsSystem : IServerSystem
{
    /// <summary>The stand-in ground's top, at y = 0, under the worker's region.</summary>
    private const f32 GroundTop = 0;
    private const f32 MaxGroundHalfExtent = 4096;

    private readonly NServerEcs _world;
    private readonly ILogger<PhysicsSystem> _logger;
    private readonly GameServerInstanceConfig _config;
    private readonly string? _levelName;
    private readonly IAssetSource? _assets;
    private readonly List<BodyId> _staticBodies = [];
    private BodyId _ground;
    private LevelColliderSet? _pendingLevel;
    private readonly PhysicsWorld _physics = new();
    private readonly Dictionary<(ColliderShape, Vector3), Shape> _shapes = [];
    private readonly Action _tickLocked;
    private f32 _deltaTime;

    /// <summary>Changes after this version are looked at next tick; physics' own writes are newer, too.</summary>
    private u32 _seenVersion;

    /// <param name="server">Names the level to load; without it the stand-in ground stays.</param>
    /// <param name="assets">Where the level comes from; null when the worker has no asset server.</param>
    public PhysicsSystem(NServerEcs world, GameServerInstanceConfig config, ILogger<PhysicsSystem> logger,
        ServerConfiguration? server = null, IAssetSource? assets = null)
    {
        _world = world;
        _logger = logger;
        _config = config;
        _levelName = server?.Level;
        _assets = assets;
        _tickLocked = TickLocked;
        AddGround(config);
    }

    public PhysicsWorld Physics => _physics;

    /// <summary>The level geometry in use, or null while the stand-in ground is.</summary>
    public LevelColliderSet? Level { get; private set; }

    public Task StartAsync(CancellationToken token = default)
    {
        if (_levelName is null) return Task.CompletedTask;
        if (_assets is null)
        {
            _logger.LogWarning("Level {Level} has no collision here: the worker has no asset server; a flat ground stands in",
                _levelName);
            return Task.CompletedTask;
        }

        _ = Task.Run(() => LoadLevelAsync(_levelName, _assets, token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>Replaces the static world with <paramref name="level"/> at the start of the next tick.</summary>
    public void UseLevel(LevelColliderSet level) => Volatile.Write(ref _pendingLevel, level);

    private async Task LoadLevelAsync(string levelName, IAssetSource assets, CancellationToken token)
    {
        try
        {
            var (min, max) = RegionBounds(_config, margin: 1);
            var level = await LevelColliders.LoadAsync(assets, levelName,
                (lower, upper) => lower.X <= max.X && upper.X >= min.X && lower.Z <= max.Y && upper.Z >= min.Y, token);
            UseLevel(level);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Level {Level} has no collision: it could not be loaded; a flat ground stands in", levelName);
        }
    }

    public void Tick(UpdateInfo info) => Step(info.DeltaTime);

    public void Step(f32 deltaTime)
    {
        using var trace = Instrumentation.NamedTrace("PhysicsSystem.Step");
        _deltaTime = deltaTime;
        _world.DoLocked(_tickLocked);
    }

    private void TickLocked()
    {
        if (Interlocked.Exchange(ref _pendingLevel, null) is { } level) ApplyLevel(level);

        foreach (var body in _world.DeletedBodies)
            if (_physics.IsValid(body)) _physics.DestroyBody(body);
        _world.DeletedBodies.Clear();

        foreach (var entity in _world.RigidBody.ChangedSince(_seenVersion)) Rebuild(entity);
        foreach (var entity in _world.Scale.ChangedSince(_seenVersion)) Rebuild(entity);
        foreach (var entity in _world.Position.ChangedSince(_seenVersion)) ApplyPose(entity);
        foreach (var entity in _world.Rotation.ChangedSince(_seenVersion)) ApplyPose(entity);
        foreach (var entity in _world.Velocity.ChangedSince(_seenVersion)) ApplyVelocity(entity);

        _physics.Step(_deltaTime);

        for (var i = 0; i < _physics.AwakeCount; i++) WriteBack(_physics.AwakeBody(i));
        foreach (var body in _physics.FellAsleep)
            if (_physics.IsValid(body)) WriteBack(body);

        // Our writes are in the current version; anything after them in this tick is too, and is caught by value.
        _seenVersion = _world.Version - 1;
    }

    private void Rebuild(EntityId entity)
    {
        var has = _world.RigidBody.TryGet(entity, out var definition);
        var scale = _world.Scale.TryGet(entity, out var s) ? s.Value : Vector3.One;
        if (_world.PhysicsBody.TryGet(entity, out var existing))
        {
            if (has && Same(existing.Definition, definition) && existing.Scale == scale) return;
            if (_physics.IsValid(existing.Body)) _physics.DestroyBody(existing.Body);
            _world.PhysicsBody.Remove(entity);
        }

        if (!has) return;
        if (!_world.Position.TryGet(entity, out var position))
        {
            _logger.LogWarning("{Entity} has a RigidBody but no Position; it gets no body", entity);
            return;
        }

        if (ShapeFor(definition, scale) is not { } shape)
        {
            _logger.LogWarning("{Entity} has a {Shape} RigidBody of size {Size} at scale {Scale}; it gets no body",
                entity, definition.Shape, definition.Size, scale);
            return;
        }

        var velocity = _world.Velocity.TryGet(entity, out var v) ? v : default;
        var body = _physics.CreateBody(new BodyDesc(shape)
        {
            Type = definition.Type,
            Position = position.Value,
            Rotation = _world.Rotation.TryGet(entity, out var rotation) ? rotation.Value : Quaternion.Identity,
            LinearVelocity = velocity.Linear,
            AngularVelocity = velocity.Angular,
            Material = SurfaceMaterials.Get(definition.Material),
            UserData = Pack(entity),
        });
        _world.PhysicsBody.Set(entity, new PhysicsBody { Body = body, Definition = definition, Scale = scale });
    }

    private void ApplyPose(EntityId entity)
    {
        if (!_world.PhysicsBody.TryGet(entity, out var link) || !_physics.IsValid(link.Body)) return;
        ref readonly var body = ref _physics.Get(link.Body);
        var origin = _world.Position.Get(entity).Value;
        var rotation = _world.Rotation.TryGet(entity, out var r) ? r.Value : body.Rotation;
        if (origin == body.Origin && rotation == body.Rotation) return;
        _physics.SetTransform(link.Body, origin, rotation);
    }

    private void ApplyVelocity(EntityId entity)
    {
        if (!_world.PhysicsBody.TryGet(entity, out var link) || !_physics.IsValid(link.Body)) return;
        ref readonly var body = ref _physics.Get(link.Body);
        if (body.Type == BodyType.Static || !_world.Velocity.TryGet(entity, out var velocity)) return;
        if (velocity.Linear == body.LinearVelocity && velocity.Angular == body.AngularVelocity) return;
        _physics.SetVelocity(link.Body, velocity.Linear, velocity.Angular);
    }

    private void WriteBack(BodyId id)
    {
        ref readonly var body = ref _physics.Get(id);
        if (body.UserData == 0) return; // a body without an entity, such as the ground
        var entity = Unpack(body.UserData);
        if (!_world.Position.Has(entity)) return;

        ref var position = ref _world.Position.Edit(entity);
        position.Value = body.Origin;
        if (_world.Rotation.Has(entity)) _world.Rotation.Edit(entity).Value = body.Rotation;
        else _world.Rotation.Set(entity, new Rotation(body.Rotation));
        var velocity = new Velocity { Linear = body.LinearVelocity, Angular = body.AngularVelocity };
        if (!_world.Velocity.TryGet(entity, out var old) || old.Linear != velocity.Linear || old.Angular != velocity.Angular)
            _world.Velocity.Set(entity, velocity);
    }

    /// <summary>Shapes are shared by every body with the same kind and size, so a thousand crates make one hull.</summary>
    private Shape? ShapeFor(in RigidBody definition, Vector3 scale)
    {
        var size = definition.Size * scale;
        var valid = definition.Shape switch
        {
            ColliderShape.Box => size is { X: > 0, Y: > 0, Z: > 0 },
            ColliderShape.Sphere => size.X > 0,
            ColliderShape.Capsule => size is { X: > 0, Y: >= 0 },
            _ => false,
        };
        if (!valid) return null;

        if (_shapes.TryGetValue((definition.Shape, size), out var shape)) return shape;
        shape = definition.Shape switch
        {
            ColliderShape.Box => ConvexHull.Box(size),
            ColliderShape.Sphere => new SphereShape(size.X),
            _ => new CapsuleShape(size.Y, size.X),
        };
        _shapes.Add((definition.Shape, size), shape);
        return shape;
    }

    private void ApplyLevel(LevelColliderSet level)
    {
        foreach (var body in _staticBodies)
            if (_physics.IsValid(body)) _physics.DestroyBody(body);
        _staticBodies.Clear();
        if (_physics.IsValid(_ground)) _physics.DestroyBody(_ground); // wakes what rested on it
        _ground = BodyId.None;

        var triangles = 0;
        foreach (var collider in level.Colliders)
        {
            _staticBodies.Add(_physics.CreateBody(new BodyDesc(collider.Shape)
            {
                Type = BodyType.Static,
                Position = collider.Transform.Position,
                Rotation = collider.Transform.Rotation,
                Material = collider.Material,
            }));
            if (collider.Shape is TriangleMeshShape mesh) triangles += mesh.TriangleCount;
        }

        Level = level;
        _logger.LogInformation(
            "Level {Level} collides: {Colliders} meshes, {Triangles} triangles near this region ({Skipped} instances left out), revision {Revision}",
            _levelName ?? "(set directly)", level.Colliders.Count, triangles, level.Skipped, level.Revision);
    }

    /// <summary>The region's ground-plane bounds (x, z), grown by <paramref name="margin"/> chunks.</summary>
    private static (Vector2 Min, Vector2 Max) RegionBounds(GameServerInstanceConfig config, i32 margin)
    {
        var area = config.InitialRegion.Area;
        var chunk = config.GridInfo.ChunkSize;
        var grow = new Vector2(chunk.X, chunk.Z) * margin;
        return (new Vector2(area.Min.X * (f32)chunk.X, area.Min.Z * (f32)chunk.Z) - grow,
            new Vector2(area.Max.X * (f32)chunk.X, area.Max.Z * (f32)chunk.Z) + grow);
    }

    private void AddGround(GameServerInstanceConfig config)
    {
        var (min, max) = RegionBounds(config, margin: 1);
        var center = (min + max) / 2;
        // Larger boxes lose precision in the contact maths; regions beyond this get ground only near their middle.
        var half = Vector2.Min((max - min) / 2, new Vector2(MaxGroundHalfExtent));
        if (half.X <= 0 || half.Y <= 0) return;
        _ground = _physics.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(half.X, 1, half.Y)))
        {
            Type = BodyType.Static,
            Position = new Vector3(center.X, GroundTop - 1, center.Y),
            Material = SurfaceMaterials.Get(SurfaceMaterial.Stone),
        });
    }

    private static bool Same(in RigidBody a, in RigidBody b) =>
        a.Type == b.Type && a.Shape == b.Shape && a.Size == b.Size && a.Material == b.Material;

    private static u64 Pack(EntityId entity) => (u64)(u32)entity.Index << 32 | entity.Generation;
    private static EntityId Unpack(u64 data) => new((i32)(data >> 32), (u32)data);
}
