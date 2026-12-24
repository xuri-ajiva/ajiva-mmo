using System.Numerics;

namespace Server.Common.Assets.Cooking.Shapes;

/// <summary>Collects the triangles of one mesh of a shape, with counter-clockwise front faces.</summary>
/// <param name="detailWorth">See <see cref="MeshSource.DetailWorth"/>.</param>
internal sealed class ShapeMesh(string name, f32 detailWorth = 1)
{
    private readonly List<Vector3> _positions = [];
    private readonly List<Vector3> _normals = [];
    private readonly List<Vector2> _texCoords = [];
    private readonly List<u32> _indices = [];

    private static readonly (f32, f32)[] Corners = [(-1, -1), (1, -1), (1, 1), (-1, 1)];

    public bool IsEmpty => _indices.Count == 0;

    public MeshSource ToSource() => new()
    {
        Name = name,
        Positions = [.. _positions],
        Normals = [.. _normals],
        TexCoords0 = [.. _texCoords],
        Indices = [.. _indices],
        DetailWorth = detailWorth,
    };

    public u32 Vertex(Vector3 position, Vector3 normal, Vector2 texCoord = default)
    {
        _positions.Add(position);
        _normals.Add(normal);
        _texCoords.Add(texCoord);
        return (u32)_positions.Count - 1;
    }

    public void Triangle(u32 a, u32 b, u32 c) => _indices.AddRange([a, b, c]);

    public void Quad(u32 a, u32 b, u32 c, u32 d)
    {
        Triangle(a, b, c);
        Triangle(a, c, d);
    }

    /// <summary>A round bar along points, as thick as each one's radius.</summary>
    public void Tube(ReadOnlySpan<(Vector3 At, f32 Radius)> points, i32 sides, bool capped)
    {
        var direction = Vector3.Normalize(points[1].At - points[0].At);
        var side = Vector3.Normalize(Vector3.Cross(direction, MathF.Abs(direction.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
        var first = (u32)_positions.Count;
        var along = 0f;
        for (var i = 0; i < points.Length; i++)
        {
            var (at, radius) = points[i];
            if (i > 0) along += Vector3.Distance(at, points[i - 1].At);
            direction = Vector3.Normalize(points[Math.Min(i + 1, points.Length - 1)].At - points[Math.Max(i - 1, 0)].At);
            // Carried along, so that the bar doesn't twist.
            side = Vector3.Normalize(side - direction * Vector3.Dot(side, direction));
            var up = Vector3.Cross(direction, side);
            for (var k = 0; k <= sides; k++)
            {
                var (sin, cos) = MathF.SinCos(k * MathF.Tau / sides);
                var normal = side * cos + up * sin;
                Vertex(at + normal * radius, normal, new Vector2(k / (f32)sides, along));
            }
        }

        var ring = (u32)sides + 1;
        for (var i = 0u; i + 1 < points.Length; i++)
        {
            for (var k = 0u; k < sides; k++)
            {
                var a = first + i * ring + k;
                Quad(a, a + 1, a + ring + 1, a + ring);
            }
        }

        if (!capped) return;
        Cap(points[0].At, -Vector3.Normalize(points[1].At - points[0].At), first, flipped: true);
        Cap(points[^1].At, Vector3.Normalize(points[^1].At - points[^2].At), first + ((u32)points.Length - 1) * ring, flipped: false);

        void Cap(Vector3 middle, Vector3 normal, u32 from, bool flipped)
        {
            var center = Vertex(middle, normal);
            for (var k = 0u; k < sides; k++)
            {
                var a = Vertex(_positions[(i32)(from + k)], normal);
                var b = Vertex(_positions[(i32)(from + k + 1)], normal);
                if (flipped) Triangle(center, b, a);
                else Triangle(center, a, b);
            }
        }
    }

    /// <summary>
    /// A profile of distances from the vertical axis and heights, turned around it. Going up it, outside is on the right.
    /// </summary>
    public void Lathe(ReadOnlySpan<Vector2> profile, Vector3 at, i32 sides, f32 sharpDegrees)
    {
        var sharp = MathF.Cos(f32.DegreesToRadians(sharpDegrees));
        for (var i = 0; i + 1 < profile.Length; i++)
        {
            var own = Outward(profile, i);
            // Smooth over to the neighbours unless there is an edge.
            var start = i > 0 && Vector2.Dot(own, Outward(profile, i - 1)) > sharp ? Vector2.Normalize(own + Outward(profile, i - 1)) : own;
            var end = i + 2 < profile.Length && Vector2.Dot(own, Outward(profile, i + 1)) > sharp
                ? Vector2.Normalize(own + Outward(profile, i + 1))
                : own;
            var first = (u32)_positions.Count;
            for (var k = 0; k <= sides; k++)
            {
                var (sin, cos) = MathF.SinCos(k * MathF.Tau / sides);
                foreach (var (point, normal) in ((Vector2, Vector2)[])[(profile[i], start), (profile[i + 1], end)])
                    Vertex(at + new Vector3(point.X * cos, point.Y, point.X * sin), new Vector3(normal.X * cos, normal.Y, normal.X * sin),
                        new Vector2(k / (f32)sides, point.Y));
            }

            for (var k = 0u; k < sides; k++)
            {
                var a = first + k * 2;
                Quad(a, a + 1, a + 3, a + 2);
            }
        }

        static Vector2 Outward(ReadOnlySpan<Vector2> profile, i32 i)
        {
            var way = Vector2.Normalize(profile[i + 1] - profile[i]);
            return new Vector2(way.Y, -way.X);
        }
    }

    /// <summary>A flat board with a convex outline that goes counter-clockwise, seen from its front at +Z.</summary>
    public void Plate(ReadOnlySpan<Vector2> outline, f32 depth, Vector3 middle, Quaternion rotation)
    {
        var (min, max) = (outline[0], outline[0]);
        foreach (var point in outline) (min, max) = (Vector2.Min(min, point), Vector2.Max(max, point));
        foreach (var side in (ReadOnlySpan<f32>)[1, -1])
        {
            var first = (u32)_positions.Count;
            foreach (var point in outline)
                Vertex(Place(point, side), Vector3.Transform(Vector3.UnitZ * side, rotation), (point - min) / (max - min));
            for (var i = 1u; i + 1 < outline.Length; i++)
            {
                if (side > 0) Triangle(first, first + i, first + i + 1);
                else Triangle(first, first + i + 1, first + i);
            }
        }

        for (var i = 0; i < outline.Length; i++)
        {
            var (from, to) = (outline[i], outline[(i + 1) % outline.Length]);
            var way = Vector2.Normalize(to - from);
            var normal = Vector3.Transform(new Vector3(way.Y, -way.X, 0), rotation);
            Quad(Vertex(Place(from, -1), normal), Vertex(Place(to, -1), normal), Vertex(Place(to, 1), normal), Vertex(Place(from, 1), normal));
        }

        Vector3 Place(Vector2 point, f32 side) => middle + Vector3.Transform(new Vector3(point, side * depth / 2), rotation);
    }

    public void Box(Vector3 middle, Vector3 size, Quaternion rotation)
    {
        foreach (var axis in (ReadOnlySpan<Vector3>)[Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ])
        {
            foreach (var sign in (ReadOnlySpan<f32>)[1, -1])
            {
                var normal = axis * sign;
                var u = axis == Vector3.UnitY ? Vector3.UnitX : Vector3.UnitY;
                var v = Vector3.Cross(normal, u);
                Span<u32> corners = stackalloc u32[4];
                foreach (var (i, (a, b)) in Corners.Index())
                    corners[i] = Vertex(middle + Vector3.Transform((normal + u * a + v * b) * size / 2, rotation),
                        Vector3.Transform(normal, rotation), new Vector2(a, b) * 0.5f + new Vector2(0.5f));
                Quad(corners[0], corners[1], corners[2], corners[3]);
            }
        }
    }
}
