using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using GlmSharp;
using Engine.Interception;

namespace Engine.Client.Renderer.Resources;

/// <summary>
/// Cuts a mesh made at run time into meshlets of a single level: compact patches of up to
/// <see cref="MeshletPacker.MaxTriangles"/> triangles that the GPU culls as one. Asset meshes are cut by the cooker.
/// </summary>
/// <remarks>
/// Each patch grows over shared vertices by the triangle that adds the fewest vertices and keeps it roundest and
/// flattest. Where nothing is connected, it continues with the next triangle along a space-filling curve, which is a
/// near one. Takes about a microsecond per triangle, so build off the render thread.
/// </remarks>
[ExcludeFromInterception]
public static class MeshletBuilder
{
    /// <param name="indices">Triangle list; every index lies within <paramref name="vertices"/>.</param>
    public static MeshletMesh Build(ReadOnlySpan<SceneVertex> vertices, ReadOnlySpan<u32> indices)
    {
        if (indices.Length == 0 || indices.Length % 3 != 0)
            throw new ArgumentException($"{indices.Length} indices are not whole triangles.", nameof(indices));

        var positions = new Vector3[vertices.Length];
        for (var v = 0; v < positions.Length; v++) positions[v] = Unsafe.BitCast<vec3, Vector3>(vertices[v].Position);
        var builder = new Patches(positions, indices);
        while (builder.Next() is var triangle and >= 0) builder.Add(triangle);
        builder.Close();
        return builder.Packer.Finish(indices);
    }

    /// <summary>The state of one build: the meshlet being grown and the triangles not yet taken.</summary>
    [ExcludeFromInterception]
    private ref struct Patches
    {
        // How much a candidate's distance and its bend away from the meshlet's normal weigh against one new vertex.
        private const f32 DistanceWeight = 0.5f, BendWeight = 0.5f;

        public readonly MeshletPacker Packer;

        private readonly ReadOnlySpan<u32> _indices;
        private readonly (Vector3 Center, Vector3 Normal)[] _shapes;

        // Per vertex, the triangles around it not yet taken: a run of _around, and how many of it are left.
        private readonly i32[] _firstAround, _leftAround, _around;

        // Every triangle along a space-filling curve, and how far it has been searched for one not yet taken.
        private readonly i32[] _curve;
        private i32 _curvePosition;
        private readonly bool[] _taken;

        private readonly bool[] _used; // Per vertex, whether the current meshlet has it.
        private readonly List<u32> _distinct = new(MeshletPacker.MaxVertices); // The vertices of the current meshlet, each once.
        private readonly u32[] _ordered; // The corners of the taken triangles, in the order taken.
        private readonly f32 _typicalRadius;
        private i32 _count, _firstTriangle;
        private Vector3 _centerSum, _normalSum;

        public Patches(Vector3[] positions, ReadOnlySpan<u32> indices)
        {
            var triangles = indices.Length / 3;
            Packer = new MeshletPacker(positions);
            _indices = indices;
            _ordered = new u32[indices.Length];
            _taken = new bool[triangles];
            _used = new bool[positions.Length];

            _shapes = new (Vector3, Vector3)[triangles];
            var area = 0.0;
            for (var t = 0; t < triangles; t++)
            {
                var (a, b, c) = (positions[indices[t * 3]], positions[indices[t * 3 + 1]], positions[indices[t * 3 + 2]]);
                var normal = Vector3.Cross(b - a, c - a);
                var length = normal.Length();
                _shapes[t] = ((a + b + c) / 3, length > 0 ? normal / length : Vector3.Zero);
                area += length / 2;
            }

            _typicalRadius = MathF.Max((f32)Math.Sqrt(area / triangles * MeshletPacker.MaxTriangles / Math.PI), 1e-12f);
            _curve = Curve(_shapes);

            _leftAround = new i32[positions.Length];
            foreach (var index in indices) _leftAround[index]++;
            _firstAround = new i32[positions.Length];
            for (var v = 1; v < positions.Length; v++) _firstAround[v] = _firstAround[v - 1] + _leftAround[v - 1];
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
            if (MeshletTriangles is > 0 and < MeshletPacker.MaxTriangles)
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
            if (MeshletTriangles == MeshletPacker.MaxTriangles ||
                MeshletTriangles + 1 + _distinct.Count + NewVertices(triangle) > MeshletPacker.MaxVertices) Close();

            for (var corner = 0; corner < 3; corner++)
            {
                var vertex = _indices[triangle * 3 + corner];
                if (!_used[vertex])
                {
                    _used[vertex] = true;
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
            Packer.Add(_ordered.AsSpan((_firstTriangle * 3)..(_count * 3)));
            foreach (var vertex in _distinct) _used[vertex] = false;
            _distinct.Clear();
            _firstTriangle = _count;
            (_centerSum, _normalSum) = (Vector3.Zero, Vector3.Zero);
        }

        private readonly i32 NewVertices(i32 triangle)
        {
            var count = 0;
            for (var corner = 0; corner < 3; corner++)
                if (!_used[_indices[triangle * 3 + corner]]) count++;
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
}
