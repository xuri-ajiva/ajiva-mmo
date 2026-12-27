using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>
/// A box that changes what happens to dynamic bodies whose mass centre is in it. Where volumes overlap, the one with
/// the higher <see cref="Priority"/> decides, for each effect it has.
/// </summary>
/// <param name="Transform">The box's centre and orientation.</param>
/// <param name="HalfExtents">Half its size, in its own frame.</param>
public readonly record struct PhysicsVolume(RigidTransform Transform, Vector3 HalfExtents)
{
    /// <summary>Instead of <see cref="PhysicsSettings.Gravity"/>, in world space, in m/s².</summary>
    public Vector3? Gravity { get; init; }

    /// <summary>How fast the air (or water) in it moves, in world space, in m/s. Needs <see cref="Drag"/> to act.</summary>
    public Vector3 Wind { get; init; }

    /// <summary>
    /// The share of the difference to <see cref="Wind"/> a body loses per second; spin slows down as fast. Without
    /// wind it brakes, like water. The same for heavy and light bodies.
    /// </summary>
    public f32? Drag { get; init; }

    /// <summary>Bodies that enter it, or fly through it in one step, are listed in <see cref="PhysicsWorld.Discarded"/>.</summary>
    public bool Discards { get; init; }

    public i32 Priority { get; init; }

    /// <summary>The layers it does something to; the others don't notice it.</summary>
    public LayerMask Layers { get; init; } = LayerMask.All;

    internal bool Moves => Gravity is not null || Drag is not null;

    public Aabb Bounds
    {
        get
        {
            var reach = Vector3.Abs(Transform.Rotate(new Vector3(HalfExtents.X, 0, 0))) +
                        Vector3.Abs(Transform.Rotate(new Vector3(0, HalfExtents.Y, 0))) +
                        Vector3.Abs(Transform.Rotate(new Vector3(0, 0, HalfExtents.Z)));
            return new Aabb(Transform.Position - reach, Transform.Position + reach);
        }
    }

    public bool Contains(Vector3 point)
    {
        var local = Vector3.Abs(Transform.ApplyInverse(point));
        return local.X <= HalfExtents.X && local.Y <= HalfExtents.Y && local.Z <= HalfExtents.Z;
    }

    /// <summary>Whether the line between two points goes through it.</summary>
    public bool Crosses(Vector3 from, Vector3 to)
    {
        var start = Transform.ApplyInverse(from);
        var way = Transform.ApplyInverse(to) - start;
        var (enter, exit) = (0f, 1f);
        for (var axis = 0; axis < 3; axis++)
        {
            if (way[axis] == 0)
            {
                if (MathF.Abs(start[axis]) > HalfExtents[axis]) return false;
                continue;
            }

            var a = (-HalfExtents[axis] - start[axis]) / way[axis];
            var b = (HalfExtents[axis] - start[axis]) / way[axis];
            enter = MathF.Max(enter, MathF.Min(a, b));
            exit = MathF.Min(exit, MathF.Max(a, b));
        }

        return enter <= exit;
    }
}
