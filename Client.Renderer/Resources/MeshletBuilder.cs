using System.Numerics;
using System.Runtime.CompilerServices;
using Client.Wgsl;
using GlmSharp;
using Interception;

namespace Client.Renderer.Resources;

/// <summary>
/// A mesh cut into meshlets, with every offset relative to the mesh. See <see cref="MeshletBuilder"/>.
/// </summary>
/// <param name="Meshlets">Bounds, and ranges of the two lists below.</param>
/// <param name="Vertices">
/// Per meshlet, the mesh's vertices it uses. Some appear twice, so that the first corner of the meshlet's triangle n is
/// always its vertex n: a fragment shader learns from a flat-interpolated index which triangle it draws.
/// </param>
/// <param name="Triangles">Per triangle its three corners, each an 8-bit index into its meshlet's vertices.</param>
/// <param name="Center">Centre of a sphere and of a box around the mesh, in object space.</param>
/// <param name="HalfExtents">Of the box.</param>
public sealed record MeshletMesh(Meshlet[] Meshlets, u32[] Vertices, u32[] Triangles, Vector3 Center,
    f32 Radius, Vector3 HalfExtents);

/// <summary>
/// Cuts a triangle list into meshlets: compact patches of up to <see cref="MaxTriangles"/> triangles that the GPU culls
/// as one, each with a bounding sphere and a cone around its normals.
/// </summary>
/// <remarks>
/// Each patch grows over shared vertices by the triangle that adds the fewest vertices and keeps it roundest and
/// flattest. Where nothing is connected, it continues with the next triangle along a space-filling curve, which is a
/// near one. Takes about a microsecond per triangle, so build off the render thread.
/// </remarks>
[ExcludeFromInterception]
public static class MeshletBuilder
{
    /// <summary>The thread count of <see cref="MeshletIndexShader"/>, which writes one triangle per thread.</summary>
    public const i32 MaxTriangles = 128;

    /// <summary>
    /// What fits the 8 bits of a drawn index that name a meshlet's vertex. Triangles and distinct vertices together stay
    /// within it, which leaves room for a first corner per triangle.
    /// </summary>
    public const i32 MaxVertices = 256;

    /// <summary>A cone that never culls: no view direction lies this far along an axis.</summary>
    private const f32 NoCone = 2f;

    /// <param name="indices">Triangle list; every index lies within <paramref name="vertices"/>.</param>
    public static MeshletMesh Build(ReadOnlySpan<SceneVertex> vertices, ReadOnlySpan<u32> indices)
    {
        if (indices.Length == 0 || indices.Length % 3 != 0)
            throw new ArgumentException($"{indices.Length} indices are not whole triangles.", nameof(indices));

        var builder = new Patches(vertices, indices);
        while (builder.Next() is var triangle and >= 0) builder.Add(triangle);
        builder.Close();
        var (center, radius, halfExtents) = Bounds(vertices, indices);
        return new MeshletMesh([.. builder.Meshlets], [.. builder.MeshletVertices], builder.Triangles, center, radius,
            halfExtents);
    }

    /// <summary>The state of one build: the meshlet being grown and the triangles not yet taken.</summary>
    [ExcludeFromInterception]
    private ref struct Patches
    {
        // How much a candidate's distance and its bend away from the meshlet's normal weigh against one new vertex.
        private const f32 DistanceWeight = 0.5f, BendWeight = 0.5f;

        public readonly List<Meshlet> Meshlets;
        public readonly List<u32> MeshletVertices;
        public readonly u32[] Triangles;

        private readonly ReadOnlySpan<SceneVertex> _vertices;
        private readonly ReadOnlySpan<u32> _indices;
        private readonly (Vector3 Center, Vector3 Normal)[] _shapes;

        // Per vertex, the triangles around it not yet taken: a run of _around, and how many of it are left.
        private readonly i32[] _firstAround, _leftAround, _around;

        // Every triangle along a space-filling curve, and how far it has been searched for one not yet taken.
        private readonly i32[] _curve;
        private i32 _curvePosition;
        private readonly bool[] _taken;

        private const i32 Unused = -1, Unplaced = MaxVertices;
        private readonly i32[] _places; // Per vertex, its place in the current meshlet, Unplaced until that closes, or Unused.
        private readonly List<u32> _distinct = new(MaxVertices); // The vertices of the current meshlet, each once.
        private readonly u32[] _ordered; // The corners of the taken triangles, in the order taken.
        private readonly f32 _typicalRadius;
        private i32 _count, _firstTriangle;
        private Vector3 _centerSum, _normalSum;

        public Patches(ReadOnlySpan<SceneVertex> vertices, ReadOnlySpan<u32> indices)
        {
            var triangles = indices.Length / 3;
            _vertices = vertices;
            _indices = indices;
            Meshlets = new List<Meshlet>(triangles / MaxTriangles + 1);
            MeshletVertices = new List<u32>(vertices.Length + vertices.Length / 4);
            Triangles = new u32[triangles];
            _ordered = new u32[indices.Length];
            _taken = new bool[triangles];
            _places = new i32[vertices.Length];
            Array.Fill(_places, Unused);

            _shapes = new (Vector3, Vector3)[triangles];
            var area = 0.0;
            for (var t = 0; t < triangles; t++)
            {
                var (a, b, c) = (Position(vertices, indices[t * 3]), Position(vertices, indices[t * 3 + 1]),
                    Position(vertices, indices[t * 3 + 2]));
                var normal = Vector3.Cross(b - a, c - a);
                var length = normal.Length();
                _shapes[t] = ((a + b + c) / 3, length > 0 ? normal / length : Vector3.Zero);
                area += length / 2;
            }

            _typicalRadius = MathF.Max((f32)Math.Sqrt(area / triangles * MaxTriangles / Math.PI), 1e-12f);
            _curve = Curve(_shapes);

            _leftAround = new i32[vertices.Length];
            foreach (var index in indices) _leftAround[index]++;
            _firstAround = new i32[vertices.Length];
            for (var v = 1; v < vertices.Length; v++) _firstAround[v] = _firstAround[v - 1] + _leftAround[v - 1];
            _around = new i32[indices.Length];
            Array.Clear(_leftAround);
            for (var i = 0; i < indices.Length; i++)
            {
                var vertex = indices[i];
                _around[_firstAround[vertex] + _leftAround[vertex]++] = i / 3;
            }
        }

        private readonly i32 MeshletTriangles => _count - _firstTriangle;

        /// <summary>The triangle to add next, or -1 when all are taken.</summary>
        public i32 Next()
        {
            var best = -1;
            var bestScore = f32.PositiveInfinity;
            if (MeshletTriangles is > 0 and < MaxTriangles)
            {
                var center = _centerSum / MeshletTriangles;
                var axis = _normalSum.LengthSquared() > 0 ? Vector3.Normalize(_normalSum) : Vector3.Zero;
                foreach (var vertex in _distinct)
                {
                    foreach (var triangle in _around.AsSpan(_firstAround[vertex], _leftAround[vertex]))
                    {
                        var (shapeCenter, normal) = _shapes[triangle];
                        var score = NewVertices(triangle) +
                                    Vector3.Distance(center, shapeCenter) / _typicalRadius * DistanceWeight +
                                    (1 - Vector3.Dot(axis, normal)) * BendWeight;
                        if (score < bestScore) (best, bestScore) = (triangle, score);
                    }
                }
            }

            if (best >= 0) return best;
            while (_curvePosition < _curve.Length && _taken[_curve[_curvePosition]]) _curvePosition++;
            return _curvePosition < _curve.Length ? _curve[_curvePosition] : -1;
        }

        public void Add(i32 triangle)
        {
            if (MeshletTriangles == MaxTriangles ||
                MeshletTriangles + 1 + _distinct.Count + NewVertices(triangle) > MaxVertices) Close();

            for (var corner = 0; corner < 3; corner++)
            {
                var vertex = _indices[triangle * 3 + corner];
                if (_places[vertex] == Unused)
                {
                    _places[vertex] = Unplaced;
                    _distinct.Add(vertex);
                }

                _ordered[_count * 3 + corner] = vertex;

                // Swap it out of the vertex's run. A triangle naming a vertex twice is in there twice.
                var around = _around.AsSpan(_firstAround[vertex], _leftAround[vertex]);
                around[around.IndexOf(triangle)] = around[^1];
                _leftAround[vertex]--;
            }

            _count++;
            _taken[triangle] = true;
            _centerSum += _shapes[triangle].Center;
            _normalSum += _shapes[triangle].Normal;
        }

        /// <summary>Finishes the current meshlet.</summary>
        public void Close()
        {
            var corners = _ordered.AsSpan((_firstTriangle * 3)..(_count * 3));
            var firstVertex = MeshletVertices.Count;
            Meshlets.Add(Describe(_vertices, corners, (u32)firstVertex, (u32)_firstTriangle));

            // Turn each triangle so that it starts at a vertex no other one starts at, which then gets its place. Where
            // all three are taken, its first vertex appears again.
            for (var t = 0; t < MeshletTriangles; t++)
            {
                var triangle = corners.Slice(t * 3, 3);
                for (var turn = 0; turn < 2 && _places[triangle[0]] != Unplaced; turn++)
                    (triangle[0], triangle[1], triangle[2]) = (triangle[1], triangle[2], triangle[0]);
                if (_places[triangle[0]] == Unplaced) _places[triangle[0]] = t;
                MeshletVertices.Add(triangle[0]);
            }

            foreach (var vertex in _distinct)
            {
                if (_places[vertex] != Unplaced) continue;
                _places[vertex] = MeshletVertices.Count - firstVertex;
                MeshletVertices.Add(vertex);
            }

            for (var t = 0; t < MeshletTriangles; t++)
                Triangles[_firstTriangle + t] = (u32)(t | _places[corners[t * 3 + 1]] << 8 | _places[corners[t * 3 + 2]] << 16);

            foreach (var vertex in _distinct) _places[vertex] = Unused;
            _distinct.Clear();
            _firstTriangle = _count;
            (_centerSum, _normalSum) = (Vector3.Zero, Vector3.Zero);
        }

        private readonly i32 NewVertices(i32 triangle)
        {
            var count = 0;
            for (var corner = 0; corner < 3; corner++)
                if (_places[_indices[triangle * 3 + corner]] == Unused) count++;
            return count;
        }

        /// <summary>The triangles ordered by the Morton code of their centre, so neighbours in it are mostly near.</summary>
        private static i32[] Curve((Vector3 Center, Vector3 Normal)[] shapes)
        {
            var (min, max) = (new Vector3(f32.PositiveInfinity), new Vector3(f32.NegativeInfinity));
            foreach (var (center, _) in shapes) (min, max) = (Vector3.Min(min, center), Vector3.Max(max, center));
            var extent = max - min;
            var scale = 1023 / MathF.Max(MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z)), 1e-12f);

            var codes = new u32[shapes.Length];
            var order = new i32[shapes.Length];
            for (var t = 0; t < shapes.Length; t++)
            {
                var cell = (shapes[t].Center - min) * scale;
                codes[t] = Spread((u32)cell.X) | Spread((u32)cell.Y) << 1 | Spread((u32)cell.Z) << 2;
                order[t] = t;
            }

            Array.Sort(codes, order);
            return order;

            // Puts two zero bits between each of the lowest 10 bits.
            static u32 Spread(u32 x)
            {
                x = (x | x << 16) & 0x030000FF;
                x = (x | x << 8) & 0x0300F00F;
                x = (x | x << 4) & 0x030C30C3;
                return (x | x << 2) & 0x09249249;
            }
        }
    }

    private static Meshlet Describe(ReadOnlySpan<SceneVertex> vertices, ReadOnlySpan<u32> indices,
        u32 firstVertex, u32 firstTriangle)
    {
        var (center, radius, halfExtents) = Bounds(vertices, indices);
        var (axis, cutoff) = NormalCone(vertices, indices);
        return new Meshlet
        {
            CenterRef = center,
            Radius = radius,
            ConeAxisRef = axis,
            ConeCutoff = cutoff,
            FirstVertex = firstVertex,
            FirstTriangle = firstTriangle,
            TriangleCount = (u32)indices.Length / 3,
        };
    }

    /// <summary>A sphere around the vertices used, centred on their box, and that box.</summary>
    private static (Vector3 Center, f32 Radius, Vector3 HalfExtents) Bounds(ReadOnlySpan<SceneVertex> vertices, ReadOnlySpan<u32> indices)
    {
        var (min, max) = (new Vector3(f32.PositiveInfinity), new Vector3(f32.NegativeInfinity));
        foreach (var index in indices)
        {
            var position = Position(vertices, index);
            (min, max) = (Vector3.Min(min, position), Vector3.Max(max, position));
        }

        var center = (min + max) / 2;
        var radiusSquared = 0f;
        foreach (var index in indices)
            radiusSquared = MathF.Max(radiusSquared, Vector3.DistanceSquared(center, Position(vertices, index)));
        return (center, MathF.Sqrt(radiusSquared), (max - min) / 2);
    }

    /// <summary>
    /// The mean of the triangles' normals and the sine of the widest angle any makes with it. All triangles face away
    /// from a view direction (toward the surface) whose cosine with the axis is at least that.
    /// </summary>
    private static (Vector3 Axis, f32 Cutoff) NormalCone(ReadOnlySpan<SceneVertex> vertices, ReadOnlySpan<u32> indices)
    {
        Span<Vector3> normals = stackalloc Vector3[MaxTriangles];
        var count = 0;
        var sum = Vector3.Zero;
        for (var i = 0; i < indices.Length; i += 3)
        {
            var a = Position(vertices, indices[i]);
            var normal = Vector3.Cross(Position(vertices, indices[i + 1]) - a, Position(vertices, indices[i + 2]) - a);
            var length = normal.Length();
            if (length == 0) continue; // Covers no pixel, so it faces nowhere.
            sum += normals[count++] = normal / length;
        }

        if (sum.LengthSquared() < 1e-12f) return (Vector3.UnitZ, NoCone);
        var axis = Vector3.Normalize(sum);
        var narrowest = 1f;
        foreach (var normal in normals[..count]) narrowest = MathF.Min(narrowest, Vector3.Dot(axis, normal));
        // Nearly half a turn wide: no view sees only back faces. The margin covers rounding in the shader.
        return narrowest < 0.1f ? (axis, NoCone) : (axis, MathF.Sqrt(1 - narrowest * narrowest) + 1e-3f);
    }

    private static Vector3 Position(ReadOnlySpan<SceneVertex> vertices, u32 index) =>
        Unsafe.BitCast<vec3, Vector3>(vertices[(i32)index].Position);
}
