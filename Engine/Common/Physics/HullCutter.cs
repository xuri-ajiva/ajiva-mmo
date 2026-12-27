using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>A plane <c>dot(Normal, x) = Offset</c>; "above" is the side <see cref="Normal"/> points to.</summary>
public readonly record struct CutPlane(Vector3 Normal, f32 Offset)
{
    public static CutPlane Through(Vector3 point, Vector3 normal)
    {
        var n = Vector3.Normalize(normal);
        return new CutPlane(n, Vector3.Dot(n, point));
    }

    public f32 Distance(Vector3 p) => Vector3.Dot(Normal, p) - Offset;

    public CutPlane Flipped => new(-Normal, -Offset);
}

/// <summary>
/// Cuts convex hulls (P7): a plane splits one into two, and a convex tool cut out of one leaves at most one piece per
/// tool face. Everything stays convex and exact, so destruction never needs general CSG.
/// </summary>
/// <remarks>
/// Vertices closer to a plane than <see cref="Tolerance"/> count as on it, so a cut along a face or through a vertex
/// makes no sliver. A piece that would have no volume to speak of is left out (null).
/// </remarks>
public static class HullCutter
{
    /// <summary>Vertices this close to a plane are on it.</summary>
    public const f32 Tolerance = 1e-4f;

    /// <summary>Pieces with less volume than this (m³, a 1 cm cube) are left out.</summary>
    public const f32 MinVolume = 1e-6f;

    /// <summary>The parts of <paramref name="hull"/> below and above <paramref name="plane"/>, in the hull's frame.</summary>
    /// <returns>A part is null when nothing (or too little) of the hull is on that side.</returns>
    public static (ConvexHull? Below, ConvexHull? Above) Slice(ConvexHull hull, CutPlane plane) =>
        (Below(hull, plane), Below(hull, plane.Flipped));

    /// <summary>
    /// <paramref name="hull"/> minus the convex tool bounded by <paramref name="toolPlanes"/> (outward normals, in the
    /// hull's frame): one piece outside each tool plane that the hull reaches beyond. Without overlap, the hull itself.
    /// </summary>
    /// <param name="removed">What the tool took out, or null if it missed.</param>
    public static List<ConvexHull> Subtract(ConvexHull hull, ReadOnlySpan<CutPlane> toolPlanes, out ConvexHull? removed)
    {
        var pieces = new List<ConvexHull>();
        ConvexHull? inside = hull;
        foreach (var plane in toolPlanes)
        {
            var (below, above) = Slice(inside, plane);
            if (above is not null) pieces.Add(above);
            inside = below;
            if (inside is null) break;
        }

        if (inside is null)
        {
            // The hull lies outside one of the planes: the tool misses it.
            removed = null;
            return [hull];
        }

        removed = inside;
        return pieces;
    }

    /// <summary>The planes of a convex tool, such as a laser's cylinder, from its hull and placement in the target's frame.</summary>
    public static CutPlane[] PlanesOf(ConvexHull tool, in RigidTransform toolInTarget)
    {
        var planes = new CutPlane[tool.FaceCount];
        for (var f = 0; f < planes.Length; f++)
        {
            var face = tool.Faces[f];
            var normal = toolInTarget.Rotate(face.Normal);
            planes[f] = new CutPlane(normal, face.Offset + Vector3.Dot(normal, toolInTarget.Position));
        }

        return planes;
    }

    /// <summary>
    /// An n-sided prism around the local Y axis from <c>-halfLength</c> to <c>+halfLength</c>: a cylinder for cutting,
    /// such as a laser's beam.
    /// </summary>
    public static ConvexHull Cylinder(f32 radius, f32 halfLength, i32 sides = 12)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sides, 3);
        var vertices = new Vector3[sides * 2];
        for (var i = 0; i < sides; i++)
        {
            var angle = 2 * MathF.PI * i / sides;
            var (sin, cos) = MathF.SinCos(angle);
            vertices[i] = new Vector3(cos * radius, -halfLength, sin * radius);
            vertices[sides + i] = new Vector3(cos * radius, halfLength, sin * radius);
        }

        var faces = new i32[sides + 2][];
        var bottom = new i32[sides];
        var top = new i32[sides];
        for (var i = 0; i < sides; i++)
        {
            var next = (i + 1) % sides;
            faces[i] = [i, sides + i, sides + next, next];
            bottom[i] = i;
            top[i] = sides + sides - 1 - i;
        }

        faces[sides] = bottom;
        faces[sides + 1] = top;
        return ConvexHull.FromPolyhedron(vertices, faces);
    }

    /// <summary>The part of the hull on or below the plane.</summary>
    private static ConvexHull? Below(ConvexHull hull, CutPlane plane)
    {
        var count = hull.VertexCount;
        var distance = new f32[count]; // cuts are rare; the local functions below need it
        bool anyBelow = false, anyAbove = false;
        for (var v = 0; v < count; v++)
        {
            var d = plane.Distance(hull.Vertices[v]);
            if (MathF.Abs(d) < Tolerance) d = 0;
            distance[v] = d;
            anyBelow |= d < 0;
            anyAbove |= d > 0;
        }

        if (!anyBelow) return null;
        if (!anyAbove) return hull;

        // Kept vertices first, then one new vertex per crossed edge; faces share them, so edges pair up again.
        var vertices = new List<Vector3>();
        var remap = new i32[count];
        for (var v = 0; v < count; v++)
        {
            remap[v] = distance[v] <= 0 ? vertices.Count : -1;
            if (distance[v] <= 0) vertices.Add(hull.Vertices[v]);
        }

        var crossings = new Dictionary<(i32, i32), i32>();
        var onPlane = new List<i32>();
        for (var v = 0; v < count; v++)
            if (distance[v] == 0) onPlane.Add(remap[v]);

        var faces = new List<i32[]>();
        var loop = new List<i32>();
        for (var f = 0; f < hull.FaceCount; f++)
        {
            var indices = hull.FaceIndices(f);
            loop.Clear();
            for (var i = 0; i < indices.Length; i++)
            {
                var a = indices[i];
                var b = indices[(i + 1) % indices.Length];
                if (distance[a] <= 0) loop.Add(remap[a]);
                if (distance[a] < 0 && distance[b] > 0 || distance[a] > 0 && distance[b] < 0)
                    loop.Add(Crossing(a, b));
            }

            if (loop.Count >= 3) faces.Add([.. loop]);
        }

        // The cap: every point on the plane, counter-clockwise seen from above (its outward normal is the plane's).
        if (onPlane.Count < 3) return null;
        var center = Vector3.Zero;
        foreach (var i in onPlane) center += vertices[i];
        center /= onPlane.Count;
        var u = Geometry.Perpendicular(plane.Normal);
        var w = Vector3.Cross(plane.Normal, u);
        onPlane.Sort((x, y) => Angle(vertices[x]).CompareTo(Angle(vertices[y])));
        faces.Add([.. onPlane]);

        try
        {
            var piece = ConvexHull.FromPolyhedron(vertices.ToArray(), faces.ToArray());
            return piece.ComputeMass(1).Mass < MinVolume ? null : piece;
        }
        catch (ArgumentException)
        {
            return null; // too thin to make a valid hull: nothing worth keeping on this side
        }

        i32 Crossing(i32 a, i32 b)
        {
            var key = a < b ? (a, b) : (b, a);
            if (crossings.TryGetValue(key, out var index)) return index;
            var t = distance[key.Item1] / (distance[key.Item1] - distance[key.Item2]);
            index = vertices.Count;
            vertices.Add(Vector3.Lerp(hull.Vertices[key.Item1], hull.Vertices[key.Item2], t));
            crossings[key] = index;
            onPlane.Add(index);
            return index;
        }

        f32 Angle(Vector3 p)
        {
            var d = p - center;
            return MathF.Atan2(Vector3.Dot(d, w), Vector3.Dot(d, u));
        }
    }
}
