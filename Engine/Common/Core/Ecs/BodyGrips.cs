using System.Numerics;
using Engine.Common.Physics;

namespace Engine.Common.Core.Ecs;

/// <summary>
/// Bodies someone holds in the air, as with a gravity gun: every step gives each the velocity that brings it to where it
/// is held, so it still collides on the way. A hold ends by itself unless it is renewed, so nobody who leaves keeps one.
/// </summary>
/// <remarks>Use with the world's lock held. Works through <see cref="Velocity"/>, so <see cref="EcsPhysics"/> takes it in.</remarks>
/// <param name="isMirror">Entities that are copies of another world's, which moves them.</param>
public sealed class BodyGrips(EcsWorld world, Func<EntityId, bool>? isMirror = null)
{
    /// <summary>Seconds a hold lasts without being renewed.</summary>
    private const f32 Lasts = 0.5f;

    /// <summary>Share of the way made up per second, the fastest a held body flies, and the fastest one is thrown.</summary>
    private const f32 Pull = 12, MaxPullSpeed = 25, MaxThrowSpeed = 50;

    /// <summary>How fast a held body stops spinning, per second.</summary>
    private const f32 SpinDamping = 6;

    private readonly Dictionary<EntityId, (Vector3 At, f32 Left)> _held = [];
    private readonly ComponentStore<Position> _position = world.Store<Position>();
    private readonly ComponentStore<Velocity> _velocity = world.Store<Velocity>();
    private readonly ComponentStore<RigidBody> _rigidBody = world.Store<RigidBody>();

    /// <summary>Whether the entity is a body that can be moved at all.</summary>
    public bool CanMove(EntityId entity) =>
        world.IsAlive(entity) && _rigidBody.TryGet(entity, out var body) && body.Type == BodyType.Dynamic &&
        isMirror?.Invoke(entity) != true;

    /// <summary>Holds the entity's origin at <paramref name="at"/> for a moment; call again to go on.</summary>
    public void Hold(EntityId entity, Vector3 at)
    {
        if (IsFinite(at) && CanMove(entity)) _held[entity] = (at, Lasts);
    }

    /// <summary>Lets go; the body keeps its speed.</summary>
    public void Release(EntityId entity) => _held.Remove(entity);

    /// <summary>Lets go of the body, if it was held, and sends it off.</summary>
    public void Throw(EntityId entity, Vector3 velocity)
    {
        _held.Remove(entity);
        if (!IsFinite(velocity) || !CanMove(entity)) return;
        _velocity.TryGet(entity, out var before);
        _velocity.Set(entity, new Velocity { Linear = Clamped(velocity, MaxThrowSpeed), Angular = before.Angular });
    }

    /// <summary>Call before the physics step.</summary>
    public void Step(f32 deltaTime)
    {
        foreach (var (entity, (at, left)) in _held)
        {
            if (left <= 0 || !CanMove(entity) || !_position.TryGet(entity, out var position))
            {
                _held.Remove(entity);
                continue;
            }

            _held[entity] = (at, left - deltaTime);
            _velocity.TryGet(entity, out var velocity);
            _velocity.Set(entity, new Velocity
            {
                Linear = Clamped((at - position.Value) * Pull, MaxPullSpeed),
                Angular = velocity.Angular * MathF.Exp(-SpinDamping * deltaTime),
            });
        }
    }

    public void Clear() => _held.Clear();

    private static bool IsFinite(Vector3 v) => f32.IsFinite(v.X) && f32.IsFinite(v.Y) && f32.IsFinite(v.Z);

    private static Vector3 Clamped(Vector3 velocity, f32 most)
    {
        var speed = velocity.Length();
        return speed > most ? velocity * (most / speed) : velocity;
    }
}
