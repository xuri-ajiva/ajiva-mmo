using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>
/// Triangles of the static world, such as level geometry from a collision blob. Only static bodies may use it.
/// </summary>
/// <remarks>
/// A triangle collides as a thin prism behind it, from whichever side the other body's centre is on. Winding doesn't
/// matter, and open geometry (a single floor quad) works. A bounding volume tree finds the triangles near a body.
/// </remarks>
public sealed class TriangleMeshShape : Shape
{
    private const i32 LeafSize = 4;

    /// <summary>Neighbours whose normals agree this closely (10°, either winding) share an inactive edge.</summary>
    private const f32 FlatEdge = 0.985f;

    /// <summary>Vertices this close count as one when finding neighbours: cooked meshes repeat them at UV seams.</summary>
    private const f32 WeldDistance = 1e-4f;

    private readonly Vector3[] _vertices;
    private readonly Triangle[] _triangles;
    private readonly Node[] _nodes;

    /// <param name="vertices">Positions in the body's frame.</param>
    /// <param name="indices">Three per triangle. Triangles without area are left out.</param>
    public TriangleMeshShape(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<u32> indices)
    {
        if (indices.Length % 3 != 0) throw new ArgumentException("Indices don't form whole triangles.", nameof(indices));
        _vertices = vertices.ToArray();
        var triangles = new List<Triangle>(indices.Length / 3);
        for (var i = 0; i < indices.Length; i += 3)
        {
            var (a, b, c) = ((i32)indices[i], (i32)indices[i + 1], (i32)indices[i + 2]);
            if ((u32)a >= _vertices.Length || (u32)b >= _vertices.Length || (u32)c >= _vertices.Length)
                throw new ArgumentException($"Triangle {i / 3} indexes past the {_vertices.Length} vertices.", nameof(indices));
            var normal = Vector3.Cross(_vertices[b] - _vertices[a], _vertices[c] - _vertices[a]);
            var area = normal.Length();
            if (area < 1e-8f) continue;
            triangles.Add(new Triangle(a, b, c, normal / area, i / 3, AllEdges));
        }

        if (triangles.Count == 0) throw new ArgumentException("The mesh has no triangle with an area.", nameof(indices));
        _triangles = triangles.ToArray();
        FindInactiveEdges();
        var nodes = new List<Node>(2 * _triangles.Length / LeafSize + 1);
        Build(nodes, 0, _triangles.Length);
        _nodes = nodes.ToArray();
    }

    public override ShapeKind Kind => ShapeKind.Mesh;

    public i32 TriangleCount => _triangles.Length;

    /// <summary>The bounds of all triangles, in the body's frame.</summary>
    public Aabb LocalBounds => _nodes[0].Bounds;

    /// <summary>A static body has no mass; this only answers the question.</summary>
    public override MassProperties ComputeMass(f32 density) => new(0, LocalBounds.Center, Matrix3.Identity);

    public override Aabb ComputeBounds(in RigidTransform transform)
    {
        var local = LocalBounds;
        var min = new Vector3(f32.MaxValue);
        var max = new Vector3(f32.MinValue);
        for (var i = 0; i < 8; i++)
        {
            var corner = new Vector3((i & 1) != 0 ? local.Max.X : local.Min.X, (i & 2) != 0 ? local.Max.Y : local.Min.Y,
                (i & 4) != 0 ? local.Max.Z : local.Min.Z);
            var world = transform.Apply(corner);
            min = Vector3.Min(min, world);
            max = Vector3.Max(max, world);
        }

        return new Aabb(min, max);
    }

    public override f32 ExtentFrom(Vector3 localPoint)
    {
        var local = LocalBounds;
        var far = Vector3.Max(Vector3.Abs(local.Min - localPoint), Vector3.Abs(local.Max - localPoint));
        return far.Length();
    }

    /// <summary>Adds the triangles whose bounds overlap <paramref name="box"/> (body frame) to <paramref name="found"/>.</summary>
    internal void Query(in Aabb box, List<i32> found)
    {
        Span<i32> stack = stackalloc i32[64];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            var index = stack[--top];
            ref readonly var node = ref _nodes[index];
            if (!node.Bounds.Overlaps(box)) continue;
            if (node.Count > 0)
            {
                for (var t = node.First; t < node.First + node.Count; t++)
                    if (TriangleBounds(t).Overlaps(box)) found.Add(t);
                continue;
            }

            // A median split keeps the tree about log2(triangles / 4) deep, far below the stack's size.
            stack[top++] = index + 1;
            stack[top++] = node.First;
        }
    }

    internal void GetTriangle(i32 index, out Vector3 a, out Vector3 b, out Vector3 c, out Vector3 normal)
    {
        ref readonly var t = ref _triangles[index];
        a = _vertices[t.A];
        b = _vertices[t.B];
        c = _vertices[t.C];
        normal = t.Normal;
    }

    /// <summary>
    /// Bit 0 for edge a-b, 1 for b-c, 2 for c-a: set where the edge is a real edge of the surface, an open border or a
    /// fold. A contact there may push sideways; on an inactive edge it is an artefact of where one triangle ends.
    /// </summary>
    internal u8 ActiveEdges(i32 index) => _triangles[index].ActiveEdges;

    private const u8 AllEdges = 0b111;

    private void FindInactiveEdges()
    {
        var welded = new i32[_vertices.Length];
        var first = new Dictionary<(i64, i64, i64), i32>();
        for (var v = 0; v < _vertices.Length; v++)
        {
            var p = _vertices[v] / WeldDistance;
            var key = ((i64)MathF.Round(p.X), (i64)MathF.Round(p.Y), (i64)MathF.Round(p.Z));
            welded[v] = first.TryAdd(key, v) ? v : first[key];
        }

        // Each edge with the triangles and edge bits that use it; only edges with exactly two users can be inactive.
        var edges = new Dictionary<(i32, i32), (i32 Triangle, i32 Bit, i32 OtherTriangle, i32 OtherBit, i32 Users)>();
        for (var t = 0; t < _triangles.Length; t++)
        {
            ref readonly var tri = ref _triangles[t];
            Add(welded[tri.A], welded[tri.B], t, 0);
            Add(welded[tri.B], welded[tri.C], t, 1);
            Add(welded[tri.C], welded[tri.A], t, 2);
        }

        foreach (var edge in edges.Values)
        {
            if (edge.Users != 2) continue;
            ref var t0 = ref _triangles[edge.Triangle];
            ref var t1 = ref _triangles[edge.OtherTriangle];
            if (MathF.Abs(Vector3.Dot(t0.Normal, t1.Normal)) < FlatEdge) continue;
            t0 = t0 with { ActiveEdges = (u8)(t0.ActiveEdges & ~(1 << edge.Bit)) };
            t1 = t1 with { ActiveEdges = (u8)(t1.ActiveEdges & ~(1 << edge.OtherBit)) };
        }

        void Add(i32 v0, i32 v1, i32 triangle, i32 bit)
        {
            var key = v0 < v1 ? (v0, v1) : (v1, v0);
            if (!edges.TryGetValue(key, out var found)) edges[key] = (triangle, bit, -1, -1, 1);
            else if (found.Users == 1) edges[key] = found with { OtherTriangle = triangle, OtherBit = bit, Users = 2 };
            else edges[key] = found with { Users = found.Users + 1 };
        }
    }

    /// <summary>The triangle's index in the indices the mesh was built from, stable across loads.</summary>
    internal i32 SourceIndex(i32 index) => _triangles[index].Source;

    private Aabb TriangleBounds(i32 index)
    {
        ref readonly var t = ref _triangles[index];
        var a = _vertices[t.A];
        var b = _vertices[t.B];
        var c = _vertices[t.C];
        return new Aabb(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
    }

    /// <summary>Median split along the longest axis of the triangle centres. Interior nodes keep their right child's index in First.</summary>
    private i32 Build(List<Node> nodes, i32 first, i32 count)
    {
        var bounds = TriangleBounds(first);
        var centerMin = Centroid(first);
        var centerMax = centerMin;
        for (var t = first + 1; t < first + count; t++)
        {
            var tb = TriangleBounds(t);
            bounds = new Aabb(Vector3.Min(bounds.Min, tb.Min), Vector3.Max(bounds.Max, tb.Max));
            centerMin = Vector3.Min(centerMin, Centroid(t));
            centerMax = Vector3.Max(centerMax, Centroid(t));
        }

        var index = nodes.Count;
        nodes.Add(new Node(bounds, first, count));
        if (count <= LeafSize) return index;

        var size = centerMax - centerMin;
        var axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
        var half = count / 2;
        var span = _triangles.AsSpan(first, count);
        var keys = new f32[count];
        for (var i = 0; i < count; i++) keys[i] = Axis(Centroid(first + i), axis);
        keys.AsSpan().Sort(span);

        Build(nodes, first, half);
        var right = Build(nodes, first + half, count - half);
        nodes[index] = new Node(bounds, right, 0);
        return index;
    }

    private Vector3 Centroid(i32 index)
    {
        ref readonly var t = ref _triangles[index];
        return (_vertices[t.A] + _vertices[t.B] + _vertices[t.C]) / 3;
    }

    private static f32 Axis(Vector3 v, i32 axis) => axis switch { 0 => v.X, 1 => v.Y, _ => v.Z };

    private readonly record struct Triangle(i32 A, i32 B, i32 C, Vector3 Normal, i32 Source, u8 ActiveEdges);

    /// <param name="First">A leaf's first triangle; an interior node's right child (its left child follows it).</param>
    /// <param name="Count">Triangles in a leaf; 0 for an interior node.</param>
    private readonly record struct Node(Aabb Bounds, i32 First, i32 Count);
}
