using System.Numerics;
using Common.Assets;
using Common.Physics;
using Interception;
using Microsoft.Extensions.Logging;

namespace Common.Ecs;

/// <summary>
/// Keeps a <see cref="PhysicsWorld"/> and the entities with a <see cref="RigidBody"/> in step. Server workers and game
/// clients run the same: the server is the authority and sends what clients can't work out, clients move everything
/// in between.
/// </summary>
/// <remarks>
/// <para>A step: <see cref="SyncIn"/> destroys the bodies of deleted entities, builds or rebuilds bodies whose
/// <see cref="RigidBody"/> or <see cref="Scale"/> changed, and applies edits that others made to a body's pose or
/// velocity (a teleport, a throw, a server correction); then <see cref="PhysicsWorld.Step"/>; then the caller copies
/// states back with <see cref="WriteBack"/> and ends with <see cref="EndStep"/>.</para>
/// <para>Physics' own writes and edits by others can carry the same world version, so an edit is told apart by its
/// value: a changed component whose value is not what physics wrote last is someone else's.</para>
/// <para>PROTOTYPE: one physics world for all of <see cref="Position.Level"/>, so bodies on different levels collide;
/// a world per level comes when levels are used for that.</para>
/// </remarks>
/// <summary>Gives the shape of bodies whose <see cref="RigidBody"/> doesn't describe it (<see cref="ColliderShape.Pieces"/>).</summary>
public interface IBodyShapes
{
    /// <returns>Null while it isn't known yet; ask <see cref="EcsPhysics.RebuildBody"/> once it is.</returns>
    Shape? ShapeOf(EntityId entity);
}

[ExcludeFromInterception]
public sealed class EcsPhysics
{
    private readonly EcsWorld _world;
    private readonly ILogger _logger;
    private readonly List<BodyId> _deletedBodies;
    private readonly ComponentStore<RigidBody> _rigidBody;
    private readonly ComponentStore<PhysicsBody> _link;
    private readonly ComponentStore<Position> _position;
    private readonly ComponentStore<Rotation> _rotation;
    private readonly ComponentStore<Scale> _scale;
    private readonly ComponentStore<Velocity> _velocity;
    private readonly Dictionary<(ColliderShape, Vector3), Shape> _shapes = [];
    private readonly Dictionary<StaticCollider, BodyId> _staticBodies = [];

    /// <summary>Changes after this version are looked at in the next <see cref="SyncIn"/>.</summary>
    private u32 _seenVersion;

    /// <param name="deletedBodies">
    /// The world fills it with the <see cref="PhysicsBody.Body"/> of each entity it deletes; destroyed and cleared here.
    /// </param>
    public EcsPhysics(EcsWorld world, List<BodyId> deletedBodies, ILogger logger, PhysicsSettings? settings = null)
    {
        _world = world;
        _deletedBodies = deletedBodies;
        _logger = logger;
        Physics = new PhysicsWorld(settings);
        _rigidBody = world.Store<RigidBody>();
        _link = world.Store<PhysicsBody>();
        _position = world.Store<Position>();
        _rotation = world.Store<Rotation>();
        _scale = world.Store<Scale>();
        _velocity = world.Store<Velocity>();
    }

    public PhysicsWorld Physics { get; }

    /// <summary>
    /// For a world that follows an authority, such as a game client. A dynamic body the authority put to sleep
    /// (<see cref="Velocity.Resting"/>), or one without a velocity, is static here where the authority has it, so
    /// contacts only this world sees can't move it, until the authority sends it moving again. Zero velocity alone
    /// doesn't hold a body: a part that just came loose starts at rest and must fall here too.
    /// The authority tells when its bodies wake, so nothing is missed; without this, a body could settle somewhere
    /// else and stay there, since a sleeping body gets no corrections. A body that falls asleep only here stays
    /// simulated, so what bumps into it wakes it: <see cref="Velocity.Resting"/> is the authority's to write.
    /// </summary>
    public bool HoldBodiesAtRest { get; init; }

    /// <summary>
    /// For a world that has some entities of other authorities, such as a worker the ones its neighbours have near the
    /// border: whether the entity is such a copy. What its authority sends goes to <see cref="PhysicsWorld.Follow"/>.
    /// </summary>
    public Func<EntityId, bool>? IsMirror { get; init; }

    /// <summary>
    /// Entities that must not have a body in this physics world (such as the client's own replicated player capsule,
    /// which is driven by <see cref="Character"/> instead).
    /// </summary>
    public Func<EntityId, bool>? SkipBody { get; init; }

    /// <summary>
    /// For a world that only knows the surroundings of <see cref="Focus"/>, such as a game client its loaded chunks:
    /// dynamic bodies farther than this from it are extrapolated (<see cref="BodyMode.Extrapolated"/>), so nothing
    /// simulated touches what this world doesn't have. Without a focus, or at 0, everything is simulated. Bodies
    /// cross it when <see cref="RefreshModes"/> runs.
    /// </summary>
    public f32 SimulationRadius { get; set; }

    /// <summary>The centre of <see cref="SimulationRadius"/>, such as the player.</summary>
    public Vector3? Focus { get; set; }

    /// <summary>Shapes of <see cref="ColliderShape.Pieces"/> bodies, such as parts of a destructible.</summary>
    public IBodyShapes? Shapes { get; set; }

    /// <summary>Builds the entity's body again, such as when its shape became known.</summary>
    public void RebuildBody(EntityId entity)
    {
        if (_link.TryGet(entity, out var existing))
        {
            if (Physics.IsValid(existing.Body)) Physics.DestroyBody(existing.Body);
            _link.Remove(entity);
        }

        Rebuild(entity);
    }

    /// <summary>
    /// How far, in seconds, the states that others write lag behind this world, such as a server's states arriving at
    /// a client. A pose taken in is moved forward that far along its velocity, without contacts or gravity: a falling
    /// crate is then off by half a g·t², about 5 cm for 0.1 s, instead of by its speed times the lag.
    /// </summary>
    public f32 Lead { get; set; }

    /// <summary>
    /// Where given, every body that an authority's state moved is added: what it showed before and what it has now, so
    /// what is drawn can glide there (<see cref="PoseSmoothing"/>). The one who reads the list clears it.
    /// </summary>
    public List<PoseCorrection>? Corrections { get; init; }

    /// <summary>
    /// Replaces the static world (level geometry, a stand-in ground) with <paramref name="colliders"/>, and its volumes.
    /// Colliders that were there before, with the same <see cref="StaticCollider.Shape"/> object, keep their bodies, so
    /// what rests on them isn't woken when a level streams in somewhere else.
    /// </summary>
    /// <returns>Triangles in the new static world.</returns>
    /// <param name="matrix">Which layers collide; without it, all.</param>
    public i32 SetStaticWorld(IReadOnlyList<StaticCollider> colliders, IReadOnlyList<PhysicsVolume>? volumes = null,
        CollisionMatrix? matrix = null)
    {
        Physics.Matrix = matrix ?? CollisionMatrix.All;
        Physics.SetVolumes(volumes ?? []);
        var wanted = colliders.ToHashSet();
        foreach (var (collider, body) in _staticBodies)
        {
            if (wanted.Contains(collider)) continue;
            if (Physics.IsValid(body)) Physics.DestroyBody(body); // wakes what rested on it
            _staticBodies.Remove(collider);
        }

        var triangles = 0;
        foreach (var collider in wanted)
        {
            if (collider.Shape is TriangleMeshShape mesh) triangles += mesh.TriangleCount;
            if (_staticBodies.ContainsKey(collider)) continue;
            _staticBodies.Add(collider, Physics.CreateBody(new BodyDesc(collider.Shape)
            {
                Type = BodyType.Static,
                Position = collider.Transform.Position,
                Rotation = collider.Transform.Rotation,
                Material = collider.Material,
                Layer = CollisionLayer.World,
            }));
        }

        return triangles;
    }

    /// <summary>Takes in what changed in the world since the last step. Call with the world's lock held.</summary>
    public void SyncIn()
    {
        foreach (var body in _deletedBodies)
            if (Physics.IsValid(body)) Physics.DestroyBody(body);
        _deletedBodies.Clear();

        foreach (var entity in _rigidBody.ChangedSince(_seenVersion)) Rebuild(entity);
        foreach (var entity in _scale.ChangedSince(_seenVersion)) Rebuild(entity);
        foreach (var entity in _position.ChangedSince(_seenVersion)) ApplyPose(entity);
        foreach (var entity in _rotation.ChangedSince(_seenVersion)) ApplyPose(entity);
        foreach (var entity in _velocity.ChangedSince(_seenVersion)) ApplyVelocity(entity);
    }

    /// <summary>
    /// A whole step for a world that only shows the bodies, such as a game client's: take in changes, step, write every
    /// body that moved or fell asleep back as a change, and close the world's version, so the next step only looks at
    /// what came after.
    /// </summary>
    public void StepAll(f32 deltaTime)
    {
        SyncIn();
        Physics.Step(deltaTime);
        for (var i = 0; i < Physics.AwakeCount; i++) WriteBack(Physics.AwakeBody(i), quiet: false, out _);
        foreach (var body in Physics.FellAsleep) WriteBack(body, quiet: false, out _);
        _world.CloseVersion();
        EndStep();
    }

    /// <summary>Ends a step: what was written up to now, physics' own writes included, is not looked at again.</summary>
    public void EndStep() => _seenVersion = _world.Version - 1;

    /// <summary>The entity a body belongs to, or <c>false</c> for a body without one, such as level geometry.</summary>
    public bool TryGetEntity(BodyId body, out EntityId entity)
    {
        entity = default;
        if (!Physics.IsValid(body)) return false;
        var data = Physics.Get(body).UserData;
        if (data == 0) return false;
        entity = Unpack(data);
        return _position.Has(entity);
    }

    /// <summary>
    /// Copies a body's pose and velocity into its entity. <paramref name="quiet"/> writes don't count as changes
    /// (<see cref="ComponentStore{T}.EditQuietly"/>); the caller marks them when others must know.
    /// </summary>
    /// <returns>Whether the body has an entity, which <paramref name="entity"/> then is.</returns>
    public bool WriteBack(BodyId id, bool quiet, out EntityId entity)
    {
        if (!TryGetEntity(id, out entity)) return false;
        ref readonly var body = ref Physics.Get(id);

        ref var position = ref quiet ? ref _position.EditQuietly(entity) : ref _position.Edit(entity);
        position.Value = body.Origin;
        if (_rotation.Has(entity))
        {
            ref var rotation = ref quiet ? ref _rotation.EditQuietly(entity) : ref _rotation.Edit(entity);
            rotation.Value = body.Rotation;
        }
        else
        {
            _rotation.Set(entity, new Rotation(body.Rotation));
        }

        if (_velocity.Has(entity))
        {
            ref var velocity = ref quiet ? ref _velocity.EditQuietly(entity) : ref _velocity.Edit(entity);
            velocity.Linear = body.LinearVelocity;
            velocity.Angular = body.AngularVelocity;
            if (!HoldBodiesAtRest && IsMirror?.Invoke(entity) != true) velocity.Resting = !body.IsAwake;
        }
        else
        {
            _velocity.Set(entity, new Velocity
            {
                Linear = body.LinearVelocity, Angular = body.AngularVelocity,
                Resting = !HoldBodiesAtRest && !body.IsAwake,
            });
        }

        return true;
    }

    /// <summary>Counts an entity's pose and velocity as changed, as written; see <see cref="WriteBack"/>.</summary>
    public void MarkChanged(EntityId entity)
    {
        _position.MarkChanged(entity);
        if (_rotation.Has(entity)) _rotation.MarkChanged(entity);
        if (_velocity.Has(entity)) _velocity.MarkChanged(entity);
    }

    private void Rebuild(EntityId entity)
    {
        var has = _rigidBody.TryGet(entity, out var definition) && SkipBody?.Invoke(entity) != true;
        var scale = _scale.TryGet(entity, out var s) ? s.Value : Vector3.One;
        var isNew = true;
        if (_link.TryGet(entity, out var existing))
        {
            isNew = false;
            if (has && Same(existing.Definition, definition) && existing.Scale == scale) return;
            if (Physics.IsValid(existing.Body)) Physics.DestroyBody(existing.Body);
            _link.Remove(entity);
        }

        if (!has) return;
        if (!_position.TryGet(entity, out var position))
        {
            _logger.LogWarning("{Entity} has a RigidBody but no Position; it gets no body", entity);
            return;
        }

        if (definition.Shape == ColliderShape.Pieces)
        {
            if (Shapes?.ShapeOf(entity) is not { } pieces) return; // not known yet; RebuildBody when it is
            CreateBody(entity, definition, scale, position, pieces, isNew);
            return;
        }

        if (ShapeFor(definition, scale) is not { } shape)
        {
            _logger.LogWarning("{Entity} has a {Shape} RigidBody of size {Size} at scale {Scale}; it gets no body",
                entity, definition.Shape, definition.Size, scale);
            return;
        }

        CreateBody(entity, definition, scale, position, shape, isNew);
    }

    /// <param name="isNew">
    /// The entity just got here. If it rests (it slept on the server it came from), it goes on sleeping; one whose body
    /// is only built again wakes, as its shape may no longer fit where it is.
    /// </param>
    private void CreateBody(EntityId entity, in RigidBody definition, Vector3 scale, in Position position, Shape shape,
        bool isNew)
    {
        var velocity = _velocity.TryGet(entity, out var v) ? v : default;
        var mode = ModeFor(entity, definition);
        var body = Physics.CreateBody(new BodyDesc(shape)
        {
            Type = mode switch
            {
                BodyMode.Held => BodyType.Static,
                BodyMode.Extrapolated => BodyType.Kinematic,
                _ => definition.Type,
            },
            Position = position.Value,
            Rotation = _rotation.TryGet(entity, out var rotation) ? rotation.Value : Quaternion.Identity,
            LinearVelocity = velocity.Linear,
            AngularVelocity = velocity.Angular,
            Material = SurfaceMaterials.Get(definition.Material),
            Layer = definition.Layer,
            StartAsleep = isNew && mode == BodyMode.Simulated && velocity.Resting && !HoldBodiesAtRest,
            UserData = Pack(entity),
        });
        var link = new PhysicsBody { Body = body, Definition = definition, Scale = scale, Mode = mode };
        _link.Set(entity, link);
        Followed(entity, link); // a mirror of a sleeping body stands still from the start
    }

    /// <summary>
    /// Builds again the bodies whose mode changed while nothing about them arrived, such as ones the focus moved away
    /// from. Costs a look at every body, so not every step.
    /// </summary>
    /// <returns>How many changed mode.</returns>
    public i32 RefreshModes()
    {
        _remoded.Clear();
        foreach (var entity in _world.Query(_link))
            if (ModeFor(entity, _link.Get(entity).Definition) != _link.Get(entity).Mode) _remoded.Add(entity);
        foreach (var entity in _remoded) Remode(entity, _link.Get(entity));
        return _remoded.Count;
    }

    private readonly List<EntityId> _remoded = [];

    /// <summary>How this world should move the entity's body now; see <see cref="BodyMode"/>.</summary>
    private BodyMode ModeFor(EntityId entity, in RigidBody definition)
    {
        if (definition.Type != BodyType.Dynamic) return BodyMode.Simulated;
        if (HoldBodiesAtRest && (!_velocity.TryGet(entity, out var velocity) || velocity.Resting))
            return BodyMode.Held;
        if (Focus is { } focus && SimulationRadius > 0 && _position.TryGet(entity, out var position) &&
            Vector3.DistanceSquared(position.Value, focus) > SimulationRadius * SimulationRadius)
            return BodyMode.Extrapolated;
        return BodyMode.Simulated;
    }

    /// <summary>Builds the body again when its mode changed: the authority holds it still or sends it moving.</summary>
    private bool Remode(EntityId entity, in PhysicsBody link)
    {
        if (ModeFor(entity, link.Definition) == link.Mode) return false;
        RigidTransform? before = null;
        if (Physics.IsValid(link.Body))
        {
            before = Physics.Get(link.Body).Transform;
            Physics.DestroyBody(link.Body);
        }

        _link.Remove(entity);
        Rebuild(entity);
        if (before is { } from && _link.TryGet(entity, out var rebuilt)) Corrected(entity, from, Physics.Get(rebuilt.Body).Transform);
        return true;
    }

    /// <summary>Whether the entity is a mirror; its body then has what its authority sent.</summary>
    private bool Followed(EntityId entity, in PhysicsBody link)
    {
        if (IsMirror?.Invoke(entity) != true || link.Definition.Type != BodyType.Dynamic) return false;
        _velocity.TryGet(entity, out var velocity);
        Physics.Follow(link.Body, _position.Get(entity).Value,
            _rotation.TryGet(entity, out var rotation) ? rotation.Value : Quaternion.Identity, velocity.Linear,
            velocity.Angular, velocity.Resting);
        return true;
    }

    private void ApplyPose(EntityId entity)
    {
        if (!_link.TryGet(entity, out var link) || !Physics.IsValid(link.Body)) return;
        if (Followed(entity, link)) return;
        if (Remode(entity, link)) return;
        ref readonly var body = ref Physics.Get(link.Body);
        var origin = _position.Get(entity).Value;
        var rotation = _rotation.TryGet(entity, out var r) ? r.Value : body.Rotation;
        if (origin == body.Origin && rotation == body.Rotation) return;
        if (Lead > 0 && link.Mode != BodyMode.Held && _velocity.TryGet(entity, out var velocity))
        {
            // The velocities are the mass centre's, so the centre is what moves on and what the body turns about.
            var localCenter = Vector3.Transform(body.Center - body.Origin, Quaternion.Conjugate(body.Rotation));
            var center = origin + Vector3.Transform(localCenter, rotation) + velocity.Linear * Lead;
            var turn = velocity.Angular.Length() * Lead;
            if (turn > 1e-6f)
                rotation = Quaternion.Normalize(Quaternion.Concatenate(rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.Normalize(velocity.Angular), turn)));
            origin = center - Vector3.Transform(localCenter, rotation);
        }

        Corrected(entity, body.Transform, new RigidTransform(origin, rotation));
        Physics.SetTransform(link.Body, origin, rotation);
    }

    private void Corrected(EntityId entity, in RigidTransform from, in RigidTransform to)
    {
        if (Corrections is not null && from != to) Corrections.Add(new PoseCorrection(entity, from, to));
    }

    private void ApplyVelocity(EntityId entity)
    {
        if (!_link.TryGet(entity, out var link) || !Physics.IsValid(link.Body)) return;
        if (Followed(entity, link) || Remode(entity, link)) return;
        ref readonly var body = ref Physics.Get(link.Body);
        if (body.Type == BodyType.Static || !_velocity.TryGet(entity, out var velocity)) return;
        if (velocity.Linear == body.LinearVelocity && velocity.Angular == body.AngularVelocity) return;
        Physics.SetVelocity(link.Body, velocity.Linear, velocity.Angular);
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

    private static bool Same(in RigidBody a, in RigidBody b) =>
        a.Type == b.Type && a.Shape == b.Shape && a.Size == b.Size && a.Material == b.Material && a.Layer == b.Layer;

    private static u64 Pack(EntityId entity) => (u64)(u32)entity.Index << 32 | entity.Generation;
    private static EntityId Unpack(u64 data) => new((i32)(data >> 32), (u32)data);
}
