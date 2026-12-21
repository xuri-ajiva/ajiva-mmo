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
/// <para>Physics writes poses and velocities quietly (<see cref="ComponentStore{T}.EditQuietly"/>): clients run the same
/// physics, so a body only goes out when they can't know what it does (P5). It is marked as changed when it wakes, falls
/// asleep, hits something (<see cref="PhysicsWorld.Impacts"/>), or enters another chunk (the grid must move it, and
/// the new chunk's viewers need it), and every few seconds as a correction, staggered by entity. Edits by others are
/// marked by them; physics' own marks show up as changes too, and are told apart by value as before.</para>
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
    private u64 _steps;
    private PhysicsSyncStats _stats;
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

    /// <summary>What the last step marked for sending, by reason.</summary>
    public PhysicsSyncStats LastStep => _stats;

    /// <summary>
    /// How many ticks apart an awake body's corrections are: 5 s with up to 1000 awake bodies, growing to 30 s at 20000.
    /// A sleeping body gets none; it doesn't move.
    /// </summary>
    public static u64 CorrectionInterval(i32 awake, f32 deltaTime)
    {
        var seconds = 5 + 25 * Math.Clamp((awake - 1000) / 19000f, 0, 1);
        return (u64)Math.Max(1, MathF.Round(seconds / deltaTime));
    }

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
        _steps++;
        _stats = default;

        var interval = CorrectionInterval(_physics.AwakeCount, _deltaTime);
        for (var i = 0; i < _physics.AwakeCount; i++)
        {
            var body = _physics.AwakeBody(i);
            var due = ((u64)(u32)Unpack(_physics.Get(body).UserData).Index + _steps) % interval == 0;
            if (WriteBack(body, due) && due) _stats.Corrections++;
        }

        foreach (var body in _physics.FellAsleep)
            if (_physics.IsValid(body) && WriteBack(body, mark: true)) _stats.FellAsleep++;
        foreach (var body in _physics.WokeUp)
            if (Mark(body)) _stats.WokeUp++;
        foreach (var body in _physics.Impacts)
            if (Mark(body)) _stats.Impacts++;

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

    /// <summary>Copies a body's state into its entity, quietly unless <paramref name="mark"/> or it changed chunk.</summary>
    /// <returns>Whether the body has an entity that got it.</returns>
    private bool WriteBack(BodyId id, bool mark)
    {
        ref readonly var body = ref _physics.Get(id);
        if (body.UserData == 0) return false; // a body without an entity, such as the ground
        var entity = Unpack(body.UserData);
        if (!_world.Position.Has(entity)) return false;

        ref var position = ref _world.Position.EditQuietly(entity);
        position.Value = body.Origin;
        if (_world.Rotation.Has(entity)) _world.Rotation.EditQuietly(entity).Value = body.Rotation;
        else _world.Rotation.Set(entity, new Rotation(body.Rotation));
        if (_world.Velocity.Has(entity))
        {
            ref var velocity = ref _world.Velocity.EditQuietly(entity);
            velocity.Linear = body.LinearVelocity;
            velocity.Angular = body.AngularVelocity;
        }
        else
        {
            _world.Velocity.Set(entity, new Velocity { Linear = body.LinearVelocity, Angular = body.AngularVelocity });
        }

        if (!mark && _world.Spacial.TryGet(entity, out var place) &&
            place.CurrentChunk != _world.Grid.GetChunkCoord(position.Value, position.Level))
        {
            mark = true;
            _stats.ChunkChanges++;
        }

        if (mark) MarkEntity(entity);
        return true;
    }

    /// <summary>Marks a body's pose and velocity as changed, for its viewers; the values are already written.</summary>
    private bool Mark(BodyId id)
    {
        if (!_physics.IsValid(id)) return false;
        var data = _physics.Get(id).UserData;
        if (data == 0) return false;
        var entity = Unpack(data);
        if (!_world.Position.Has(entity)) return false;
        MarkEntity(entity);
        return true;
    }

    private void MarkEntity(EntityId entity)
    {
        _world.Position.MarkChanged(entity);
        if (_world.Rotation.Has(entity)) _world.Rotation.MarkChanged(entity);
        if (_world.Velocity.Has(entity)) _world.Velocity.MarkChanged(entity);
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

/// <summary>How many bodies a physics step marked for sending, by reason. A body can count under several.</summary>
public record struct PhysicsSyncStats(i32 Corrections, i32 FellAsleep, i32 WokeUp, i32 Impacts, i32 ChunkChanges)
{
    public readonly i32 Total => Corrections + FellAsleep + WokeUp + Impacts + ChunkChanges;

    public static PhysicsSyncStats operator +(PhysicsSyncStats a, PhysicsSyncStats b) => new(a.Corrections + b.Corrections,
        a.FellAsleep + b.FellAsleep, a.WokeUp + b.WokeUp, a.Impacts + b.Impacts, a.ChunkChanges + b.ChunkChanges);
}
