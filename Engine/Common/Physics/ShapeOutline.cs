using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>Shapes as lines, for looking at them.</summary>
public static class ShapeOutline
{
    private const i32 Segments = 20;

    /// <param name="near">In world space. Of a mesh, only triangles whose bounds overlap it.</param>
    /// <param name="lines">Gets the lines, in world space.</param>
    public static void Add(Shape shape, in RigidTransform transform, in Aabb near, List<(Vector3 From, Vector3 To)> lines)
    {
        var frame = transform;
        switch (shape)
        {
            case SphereShape sphere:
                Arc(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, sphere.Radius, Segments);
                Arc(Vector3.Zero, Vector3.UnitY, Vector3.UnitZ, sphere.Radius, Segments);
                Arc(Vector3.Zero, Vector3.UnitZ, Vector3.UnitX, sphere.Radius, Segments);
                break;
            case CapsuleShape capsule:
                foreach (var side in (ReadOnlySpan<Vector3>)[Vector3.UnitX, Vector3.UnitZ])
                {
                    Arc(capsule.LocalTop, side, Vector3.UnitY, capsule.Radius, Segments / 2);
                    Arc(capsule.LocalBottom, side, -Vector3.UnitY, capsule.Radius, Segments / 2);
                    Line(capsule.LocalTop + side * capsule.Radius, capsule.LocalBottom + side * capsule.Radius);
                    Line(capsule.LocalTop - side * capsule.Radius, capsule.LocalBottom - side * capsule.Radius);
                }

                Arc(capsule.LocalTop, Vector3.UnitX, Vector3.UnitZ, capsule.Radius, Segments);
                Arc(capsule.LocalBottom, Vector3.UnitX, Vector3.UnitZ, capsule.Radius, Segments);
                break;
            case ConvexHull hull:
                foreach (var edge in hull.Edges) Line(hull.Vertices[edge.V0], hull.Vertices[edge.V1]);
                break;
            case CompoundShape compound:
                foreach (var child in compound.Children) Add(child.Shape, transform.Child(child.Transform), near, lines);
                break;
            case TriangleMeshShape mesh:
                var found = new List<i32>();
                mesh.Query(Into(transform, near), found);
                foreach (var triangle in found)
                {
                    mesh.GetTriangle(triangle, out var a, out var b, out var c, out _);
                    Line(a, b);
                    Line(b, c);
                    Line(c, a);
                }

                break;
        }

        void Line(Vector3 from, Vector3 to) => lines.Add((frame.Apply(from), frame.Apply(to)));

        // Half a circle for Segments / 2, starting along x.
        void Arc(Vector3 center, Vector3 x, Vector3 y, f32 radius, i32 segments)
        {
            for (var i = 0; i < segments; i++) Line(At(i), At(i + 1));

            Vector3 At(i32 i)
            {
                var (sin, cos) = MathF.SinCos(i * 2 * MathF.PI / Segments);
                return center + (x * cos + y * sin) * radius;
            }
        }
    }

    /// <summary>The bounds of a world-space box in a frame.</summary>
    private static Aabb Into(in RigidTransform frame, in Aabb box)
    {
        var half = (box.Max - box.Min) / 2;
        var reach = Vector3.Abs(frame.RotateInverse(new Vector3(half.X, 0, 0))) + Vector3.Abs(frame.RotateInverse(new Vector3(0, half.Y, 0))) +
                    Vector3.Abs(frame.RotateInverse(new Vector3(0, 0, half.Z)));
        return Aabb.Around(frame.ApplyInverse(box.Min + half), reach);
    }
}
