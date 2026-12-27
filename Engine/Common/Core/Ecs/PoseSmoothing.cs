using System.Numerics;
using Engine.Common.Physics;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>A body that an authority's state moved from where this world had it; see <see cref="EcsPhysics.Corrections"/>.</summary>
public readonly record struct PoseCorrection(EntityId Entity, RigidTransform From, RigidTransform To);

/// <summary>
/// Hides corrections: a body jumps to where the authority has it at once, so physics goes on from the right state, but
/// is drawn where it was and glides over within a few tenths of a second. Only for drawing.
/// </summary>
[ExcludeFromInterception]
public sealed class PoseSmoothing
{
    /// <summary>Half of what is left of an offset is gone after this long, in seconds.</summary>
    public const f32 HalfLife = 0.08f;

    /// <summary>Farther than this (m) is a teleport, not a correction: it shows at once.</summary>
    public const f32 SnapDistance = 2;

    private const f32 Settled = 0.001f;

    private readonly Dictionary<EntityId, (Vector3 Position, Quaternion Rotation)> _offsets = [];
    private readonly List<EntityId> _keys = [];

    /// <summary>Bodies drawn away from where they are.</summary>
    public i32 Count => _offsets.Count;

    /// <summary>Lets the offsets shrink over a tick, then takes in what was corrected in it and clears the list.</summary>
    public void Update(List<PoseCorrection> corrections, f32 deltaTime)
    {
        var keep = MathF.Pow(0.5f, deltaTime / HalfLife);
        _keys.Clear();
        _keys.AddRange(_offsets.Keys);
        foreach (var entity in _keys)
        {
            var (position, rotation) = _offsets[entity];
            position *= keep;
            rotation = Quaternion.Slerp(Quaternion.Identity, rotation, keep);
            if (position.LengthSquared() < Settled * Settled && MathF.Abs(rotation.W) > 0.99999f) _offsets.Remove(entity);
            else _offsets[entity] = (position, rotation);
        }

        foreach (var (entity, from, to) in corrections)
        {
            var (position, rotation) = _offsets.TryGetValue(entity, out var offset) ? offset : (Vector3.Zero, Quaternion.Identity);
            position += from.Position - to.Position;
            if (position.LengthSquared() > SnapDistance * SnapDistance) _offsets.Remove(entity);
            else _offsets[entity] = (position, Quaternion.Normalize(rotation * from.Rotation * Quaternion.Conjugate(to.Rotation)));
        }

        corrections.Clear();
    }

    /// <summary>Where to draw a body that is at <paramref name="transform"/>.</summary>
    public RigidTransform Shown(EntityId entity, in RigidTransform transform) => _offsets.TryGetValue(entity, out var offset)
        ? new RigidTransform(transform.Position + offset.Position, Quaternion.Normalize(offset.Rotation * transform.Rotation))
        : transform;
}
