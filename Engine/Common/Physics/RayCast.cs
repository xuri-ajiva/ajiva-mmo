using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>Where a ray first meets a body.</summary>
/// <param name="Distance">Along the ray's unit direction, from its origin.</param>
/// <param name="Normal">The surface's outward normal there, in world space.</param>
public readonly record struct RayHit(BodyId Body, f32 Distance, Vector3 Point, Vector3 Normal);

/// <summary>Rays against single shapes, in the shape's frame.</summary>
public static class RayCasts
{
    /// <summary>The first hit of a ray (unit <paramref name="direction"/>) with a shape placed by <paramref name="transform"/>.</summary>
    public static bool Cast(Shape shape, in RigidTransform transform, Vector3 origin, Vector3 direction, f32 maxDistance,
        out f32 distance, out Vector3 normal)
    {
        var localOrigin = transform.ApplyInverse(origin);
        var localDirection = transform.RotateInverse(direction);
        var hit = shape switch
        {
            SphereShape sphere => Sphere(Vector3.Zero, sphere.Radius, localOrigin, localDirection, maxDistance, out distance, out normal),
            CapsuleShape capsule => Capsule(capsule, localOrigin, localDirection, maxDistance, out distance, out normal),
            ConvexHull hull => Hull(hull, localOrigin, localDirection, maxDistance, out distance, out normal),
            TriangleMeshShape mesh => Mesh(mesh, localOrigin, localDirection, maxDistance, out distance, out normal),
            CompoundShape compound => Compound(compound, localOrigin, localDirection, maxDistance, out distance, out normal),
            _ => throw new NotSupportedException(shape.Kind.ToString()),
        };
        normal = transform.Rotate(normal);
        return hit;
    }

    private static bool Sphere(Vector3 center, f32 radius, Vector3 origin, Vector3 direction, f32 maxDistance,
        out f32 distance, out Vector3 normal)
    {
        distance = 0;
        normal = default;
        var m = origin - center;
        var b = Vector3.Dot(m, direction);
        var c = Vector3.Dot(m, m) - radius * radius;
        if (c > 0 && b > 0) return false; // outside and pointing away
        var discriminant = b * b - c;
        if (discriminant < 0) return false;
        distance = MathF.Max(0, -b - MathF.Sqrt(discriminant));
        if (distance > maxDistance) return false;
        normal = Vector3.Normalize(origin + direction * distance - center);
        return true;
    }

    /// <summary>A capsule as the closest of its two end spheres and its side: good enough for aiming.</summary>
    private static bool Capsule(CapsuleShape capsule, Vector3 origin, Vector3 direction, f32 maxDistance, out f32 distance,
        out Vector3 normal)
    {
        distance = f32.MaxValue;
        normal = default;
        var found = false;
        foreach (var end in (ReadOnlySpan<Vector3>)[capsule.LocalTop, capsule.LocalBottom])
            if (Sphere(end, capsule.Radius, origin, direction, maxDistance, out var d, out var n) && d < distance)
                (distance, normal, found) = (d, n, true);

        // The side: an infinite cylinder around Y, kept between the ends.
        var a = direction.X * direction.X + direction.Z * direction.Z;
        if (a > 1e-8f)
        {
            var b = origin.X * direction.X + origin.Z * direction.Z;
            var c = origin.X * origin.X + origin.Z * origin.Z - capsule.Radius * capsule.Radius;
            var discriminant = b * b - a * c;
            if (discriminant >= 0)
            {
                var d = MathF.Max(0, (-b - MathF.Sqrt(discriminant)) / a);
                var point = origin + direction * d;
                if (d <= maxDistance && d < distance && MathF.Abs(point.Y) <= capsule.HalfHeight)
                    (distance, normal, found) = (d, Vector3.Normalize(point with { Y = 0 }), true);
            }
        }

        return found;
    }

    /// <summary>Clips the ray by every face plane: it enters at the last plane it crosses inwards.</summary>
    private static bool Hull(ConvexHull hull, Vector3 origin, Vector3 direction, f32 maxDistance, out f32 distance,
        out Vector3 normal)
    {
        f32 enter = 0, exit = maxDistance;
        normal = default;
        distance = 0;
        for (var f = 0; f < hull.FaceCount; f++)
        {
            var n = hull.FaceNormal(f);
            var offset = hull.Faces[f].Offset;
            var along = Vector3.Dot(n, direction);
            var outside = Vector3.Dot(n, origin) - offset;
            if (MathF.Abs(along) < 1e-9f)
            {
                if (outside > 0) return false; // parallel and outside this face
                continue;
            }

            var t = -outside / along;
            if (along < 0)
            {
                if (t > enter) (enter, normal) = (t, n);
            }
            else if (t < exit)
            {
                exit = t;
            }

            if (enter > exit) return false;
        }

        if (normal == default) normal = -direction; // started inside
        distance = enter;
        return true;
    }

    private static bool Mesh(TriangleMeshShape mesh, Vector3 origin, Vector3 direction, f32 maxDistance, out f32 distance,
        out Vector3 normal)
    {
        distance = maxDistance;
        normal = default;
        var end = origin + direction * maxDistance;
        var found = new List<i32>();
        mesh.Query(new Aabb(Vector3.Min(origin, end), Vector3.Max(origin, end)), found);
        var hit = false;
        foreach (var index in found)
        {
            mesh.GetTriangle(index, out var a, out var b, out var c, out var n);
            if (!Triangle(a, b, c, origin, direction, out var t) || t > distance) continue;
            (distance, hit) = (t, true);
            normal = Vector3.Dot(n, direction) > 0 ? -n : n; // two-sided
        }

        return hit;
    }

    private static bool Compound(CompoundShape compound, Vector3 origin, Vector3 direction, f32 maxDistance,
        out f32 distance, out Vector3 normal)
    {
        distance = maxDistance;
        normal = default;
        var hit = false;
        foreach (var child in compound.Children)
        {
            if (!Cast(child.Shape, child.Transform, origin, direction, distance, out var d, out var n) || d > distance) continue;
            (distance, normal, hit) = (d, n, true);
        }

        return hit;
    }

    /// <summary>Möller–Trumbore, both sides.</summary>
    private static bool Triangle(Vector3 a, Vector3 b, Vector3 c, Vector3 origin, Vector3 direction, out f32 t)
    {
        t = 0;
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(direction, e2);
        var det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-12f) return false;
        var inverse = 1 / det;
        var s = origin - a;
        var u = Vector3.Dot(s, p) * inverse;
        if (u is < 0 or > 1) return false;
        var q = Vector3.Cross(s, e1);
        var v = Vector3.Dot(direction, q) * inverse;
        if (v < 0 || u + v > 1) return false;
        t = Vector3.Dot(e2, q) * inverse;
        return t >= 0;
    }
}
