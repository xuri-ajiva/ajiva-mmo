using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;

namespace AimArena.Server;

/// <summary>
/// Where every target was in the last ticks. A player sees the world as it was a while ago, so what a shot hits is worked
/// out with the targets where they were then.
/// </summary>
public sealed class TargetHistory
{
    /// <summary>In ticks; enough for a player who hears of everything a second late, and is heard a second late.</summary>
    public const i32 Length = 128;

    /// <summary>One target's poses, by tick modulo <see cref="Length"/>.</summary>
    public sealed class Track(EntityId entity, Shape shape, u64 first)
    {
        private readonly (Vector3 Position, Quaternion Rotation)[] _poses = new (Vector3, Quaternion)[Length];

        private readonly u64 _first = first;

        public readonly EntityId Entity = entity;
        public readonly Shape Shape = shape;

        public u64 Last { get; private set; } = first;

        public void Add(u64 tick, Vector3 position, Quaternion rotation)
        {
            // A tick that was left out looks like the one after it.
            for (var missing = Math.Max(Last + 1, tick < Length ? 0 : tick - Length + 1); missing < tick; missing++)
                _poses[missing % Length] = (position, rotation);
            _poses[tick % Length] = (position, rotation);
            Last = tick;
        }

        /// <summary>Where it was at <paramref name="tick"/>; the newest pose for a later one.</summary>
        /// <returns>False if it didn't exist yet, or that is too long ago.</returns>
        public bool TryGet(f64 tick, out RigidTransform pose)
        {
            pose = default;
            var oldest = Last - Math.Min(Last - _first, Length - 1);
            if (tick < oldest) return false;
            var from = Math.Min((u64)tick, Last);
            var (position, rotation) = _poses[from % Length];
            if (from < Last)
            {
                var (nextPosition, nextRotation) = _poses[(from + 1) % Length];
                var part = (f32)(tick - from);
                position = Vector3.Lerp(position, nextPosition, part);
                rotation = Quaternion.Slerp(rotation, nextRotation, part);
            }

            pose = new RigidTransform(position, rotation);
            return true;
        }
    }

    private readonly Dictionary<EntityId, Track> _tracks = [];

    public Dictionary<EntityId, Track>.ValueCollection Tracks => _tracks.Values;

    public bool TryGet(EntityId entity, [MaybeNullWhen(false)] out Track track) => _tracks.TryGetValue(entity, out track);

    /// <summary>Notes where the targets are at the start of <paramref name="tick"/>, before its physics.</summary>
    public void Record(u64 tick, EcsWorld world, PhysicsWorld physics)
    {
        var (positions, rotations, bodies) = (world.Store<Position>(), world.Store<Rotation>(), world.Store<PhysicsBody>());
        foreach (var entity in world.Query(world.Store<ArenaTarget>(), positions, rotations))
        {
            if (!_tracks.TryGetValue(entity, out var track))
            {
                // Physics makes the body in the first tick.
                if (!bodies.TryGet(entity, out var body) || !physics.IsValid(body.Body)) continue;
                _tracks[entity] = track = new Track(entity, physics.Get(body.Body).Shape, tick);
            }

            track.Add(tick, positions.Get(entity).Value, rotations.Get(entity).Value);
        }

        // Removing while enumerating a Dictionary is allowed.
        foreach (var (entity, track) in _tracks)
            if (track.Last != tick) _tracks.Remove(entity);
    }

    public void Forget(EntityId entity) => _tracks.Remove(entity);
}
