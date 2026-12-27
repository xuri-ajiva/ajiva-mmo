using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>A 3x3 matrix for inertia tensors, used as <c>y = M x</c> (column vectors), unlike <see cref="Matrix4x4"/>.</summary>
public readonly record struct Matrix3(Vector3 Row0, Vector3 Row1, Vector3 Row2)
{
    public static Matrix3 Zero => default;
    public static Matrix3 Identity => Diagonal(Vector3.One);

    public static Matrix3 Diagonal(Vector3 d) => new(new Vector3(d.X, 0, 0), new Vector3(0, d.Y, 0), new Vector3(0, 0, d.Z));

    /// <summary>The rotation as a matrix: its columns are the rotated axes.</summary>
    public static Matrix3 FromRotation(Quaternion rotation)
    {
        var x = Vector3.Transform(Vector3.UnitX, rotation);
        var y = Vector3.Transform(Vector3.UnitY, rotation);
        var z = Vector3.Transform(Vector3.UnitZ, rotation);
        return FromColumns(x, y, z);
    }

    public static Matrix3 FromColumns(Vector3 c0, Vector3 c1, Vector3 c2) =>
        new(new Vector3(c0.X, c1.X, c2.X), new Vector3(c0.Y, c1.Y, c2.Y), new Vector3(c0.Z, c1.Z, c2.Z));

    /// <summary><c>a b^T</c>.</summary>
    public static Matrix3 Outer(Vector3 a, Vector3 b) => new(a.X * b, a.Y * b, a.Z * b);

    public Vector3 Transform(Vector3 v) => new(Vector3.Dot(Row0, v), Vector3.Dot(Row1, v), Vector3.Dot(Row2, v));

    public Matrix3 Transposed => FromColumns(Row0, Row1, Row2);

    public f32 Trace => Row0.X + Row1.Y + Row2.Z;

    /// <summary>The inverse, or <see cref="Zero"/> for a singular matrix (a body that can't turn about some axis).</summary>
    public Matrix3 Inverse()
    {
        var c0 = Vector3.Cross(Row1, Row2);
        var c1 = Vector3.Cross(Row2, Row0);
        var c2 = Vector3.Cross(Row0, Row1);
        var det = Vector3.Dot(Row0, c0);
        if (MathF.Abs(det) < 1e-12f) return Zero;
        return FromColumns(c0, c1, c2) * (1 / det);
    }

    /// <summary><c>R M R^T</c>: a tensor given in a body's frame, in world space.</summary>
    public Matrix3 Rotated(Quaternion rotation)
    {
        var r = FromRotation(rotation);
        return r * this * r.Transposed;
    }

    public static Matrix3 operator *(Matrix3 a, Matrix3 b)
    {
        var bt = b.Transposed;
        return new Matrix3(
            new Vector3(Vector3.Dot(a.Row0, bt.Row0), Vector3.Dot(a.Row0, bt.Row1), Vector3.Dot(a.Row0, bt.Row2)),
            new Vector3(Vector3.Dot(a.Row1, bt.Row0), Vector3.Dot(a.Row1, bt.Row1), Vector3.Dot(a.Row1, bt.Row2)),
            new Vector3(Vector3.Dot(a.Row2, bt.Row0), Vector3.Dot(a.Row2, bt.Row1), Vector3.Dot(a.Row2, bt.Row2)));
    }

    public static Matrix3 operator *(Matrix3 a, f32 s) => new(a.Row0 * s, a.Row1 * s, a.Row2 * s);
    public static Matrix3 operator +(Matrix3 a, Matrix3 b) => new(a.Row0 + b.Row0, a.Row1 + b.Row1, a.Row2 + b.Row2);
    public static Matrix3 operator -(Matrix3 a, Matrix3 b) => new(a.Row0 - b.Row0, a.Row1 - b.Row1, a.Row2 - b.Row2);
}

/// <summary>A position and rotation; maps a shape's local space into the world.</summary>
public readonly record struct RigidTransform(Vector3 Position, Quaternion Rotation)
{
    public static RigidTransform Identity => new(Vector3.Zero, Quaternion.Identity);

    public Vector3 Apply(Vector3 local) => Position + Vector3.Transform(local, Rotation);
    public Vector3 ApplyInverse(Vector3 world) => Vector3.Transform(world - Position, Quaternion.Conjugate(Rotation));
    public Vector3 Rotate(Vector3 local) => Vector3.Transform(local, Rotation);
    public Vector3 RotateInverse(Vector3 world) => Vector3.Transform(world, Quaternion.Conjugate(Rotation));

    /// <summary>The transform that undoes this one.</summary>
    public RigidTransform Inverse
    {
        get
        {
            var inverse = Quaternion.Conjugate(Rotation);
            return new RigidTransform(Vector3.Transform(-Position, inverse), inverse);
        }
    }

    /// <summary>Where a child is in the world, given where it is in this transform's frame.</summary>
    public RigidTransform Child(in RigidTransform local) => new(Apply(local.Position), Rotation * local.Rotation);
}

/// <summary>An axis-aligned box in world space.</summary>
public readonly record struct Aabb(Vector3 Min, Vector3 Max)
{
    public static Aabb Around(Vector3 center, Vector3 halfExtents) => new(center - halfExtents, center + halfExtents);

    public bool Overlaps(in Aabb other) =>
        Min.X <= other.Max.X && Max.X >= other.Min.X &&
        Min.Y <= other.Max.Y && Max.Y >= other.Min.Y &&
        Min.Z <= other.Max.Z && Max.Z >= other.Min.Z;

    public bool Contains(in Aabb other) =>
        Min.X <= other.Min.X && Max.X >= other.Max.X &&
        Min.Y <= other.Min.Y && Max.Y >= other.Max.Y &&
        Min.Z <= other.Min.Z && Max.Z >= other.Max.Z;

    public Aabb Expanded(f32 margin) => new(Min - new Vector3(margin), Max + new Vector3(margin));

    /// <summary>Grown in the direction of <paramref name="motion"/> only, to cover where a body goes this step.</summary>
    public Aabb Swept(Vector3 motion) => new(Min + Vector3.Min(motion, Vector3.Zero), Max + Vector3.Max(motion, Vector3.Zero));

    public Vector3 Center => (Min + Max) * 0.5f;
    public Vector3 Size => Max - Min;
}

internal static class Geometry
{
    /// <summary>The point on segment <paramref name="a"/>-<paramref name="b"/> closest to <paramref name="p"/>.</summary>
    public static Vector3 ClosestOnSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        var lengthSquared = ab.LengthSquared();
        if (lengthSquared < 1e-12f) return a;
        var t = Math.Clamp(Vector3.Dot(p - a, ab) / lengthSquared, 0, 1);
        return a + ab * t;
    }

    /// <summary>The closest points between segments p1-q1 and p2-q2 (Ericson, Real-Time Collision Detection, 5.1.9).</summary>
    public static void ClosestBetweenSegments(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2, out Vector3 c1, out Vector3 c2)
    {
        const f32 epsilon = 1e-10f;
        var d1 = q1 - p1;
        var d2 = q2 - p2;
        var r = p1 - p2;
        var a = d1.LengthSquared();
        var e = d2.LengthSquared();
        var f = Vector3.Dot(d2, r);
        f32 s, t;
        if (a <= epsilon && e <= epsilon)
        {
            c1 = p1;
            c2 = p2;
            return;
        }

        if (a <= epsilon)
        {
            s = 0;
            t = Math.Clamp(f / e, 0, 1);
        }
        else
        {
            var c = Vector3.Dot(d1, r);
            if (e <= epsilon)
            {
                t = 0;
                s = Math.Clamp(-c / a, 0, 1);
            }
            else
            {
                var b = Vector3.Dot(d1, d2);
                var denominator = a * e - b * b;
                s = denominator > epsilon ? Math.Clamp((b * f - c * e) / denominator, 0, 1) : 0;
                t = (b * s + f) / e;
                if (t < 0)
                {
                    t = 0;
                    s = Math.Clamp(-c / a, 0, 1);
                }
                else if (t > 1)
                {
                    t = 1;
                    s = Math.Clamp((b - c) / a, 0, 1);
                }
            }
        }

        c1 = p1 + d1 * s;
        c2 = p2 + d2 * t;
    }

    /// <summary>Any unit vector perpendicular to the unit vector <paramref name="n"/>.</summary>
    public static Vector3 Perpendicular(Vector3 n) =>
        Vector3.Normalize(MathF.Abs(n.X) < 0.57735f ? new Vector3(0, n.Z, -n.Y) : new Vector3(n.Y, -n.X, 0));
}
