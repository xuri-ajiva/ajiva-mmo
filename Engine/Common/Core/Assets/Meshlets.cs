using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Engine.Common.Core.Assets;

/// <summary>
/// A patch of up to <see cref="MeshletPacker.MaxTriangles"/> triangles that the GPU culls as one. Lies in memory as the
/// renderer's shaders read it.
/// </summary>
/// <remarks>
/// Meshes come with coarser levels of themselves. Groups of neighbouring meshlets are simplified as one, with their
/// outer edge kept, and cut again. A meshlet is drawn where the error of the group it was made from is small enough to
/// go unseen, but that of the group it is in isn't. Both sides of any edge come to the same answer, so levels meet
/// without a gap.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct CookedMeshlet
{
    public Vector3 Center;
    public f32 Radius;

    /// <summary>Around the triangles' normals.</summary>
    public Vector3 ConeAxis;

    public f32 ConeCutoff;
    public u32 FirstVertex;
    public u32 FirstTriangle;
    public u32 TriangleCount;

    /// <summary>How many times its triangles were simplified.</summary>
    public u32 Level;

    /// <summary>Around the group it was made from.</summary>
    public Vector3 LodCenter;

    public f32 LodRadius;

    /// <summary>Around the group it is in; holds the sphere of every group that was made from.</summary>
    public Vector3 ParentCenter;

    public f32 ParentRadius;

    /// <summary>How far it may be from the original surface, in object space.</summary>
    public f32 Error;

    /// <summary>The same for what replaces it, at least <see cref="Error"/>.</summary>
    public f32 ParentError;

    private readonly u32 _padding0, _padding1;

    /// <summary>The <see cref="ParentError"/> of a meshlet nothing replaces. Finite, because shaders can't rely on infinity.</summary>
    public const f32 NeverReplaced = 1e18f;
}

/// <summary>Up to <see cref="MaxMeshlets"/> consecutive meshlets of one level, which are skipped at once.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct CookedMeshletRun
{
    /// <summary>One workgroup of the shader that tests meshlets.</summary>
    public const u32 MaxMeshlets = 64;

    /// <summary>Around all spheres of its meshlets.</summary>
    public Vector3 Center;

    public f32 Radius;
    public u32 FirstMeshlet;
    public u32 MeshletCount;

    /// <summary>The least <see cref="CookedMeshlet.Error"/> and the greatest <see cref="CookedMeshlet.ParentError"/>.</summary>
    public f32 MinError, MaxParentError;
}

/// <summary>A mesh cut into meshlets, with every offset relative to the mesh.</summary>
/// <param name="Meshlets">Bounds, and ranges of the two last lists.</param>
/// <param name="Vertices">
/// Per meshlet, the mesh's vertices it uses. Some appear twice, so that the first corner of the meshlet's triangle n is
/// always its vertex n: a fragment shader learns from a flat-interpolated index which triangle it draws.
/// </param>
/// <param name="Triangles">Per triangle its three corners, each an 8-bit index into its meshlet's vertices.</param>
/// <param name="MostDrawn">The most triangles that are drawn at once; the levels replace each other.</param>
/// <param name="Center">Centre of a sphere and of a box around the mesh, in object space.</param>
/// <param name="HalfExtents">Of the box.</param>
public sealed record MeshletMesh(CookedMeshlet[] Meshlets, CookedMeshletRun[] Runs, u32[] Vertices, u32[] Triangles,
    u32 MostDrawn, Vector3 Center, f32 Radius, Vector3 HalfExtents);

/// <summary>Writes patches of triangles as the meshlets of one <see cref="MeshletMesh"/>.</summary>
public sealed class MeshletPacker
{
    /// <summary>The renderer writes a meshlet's triangles with this many threads, one each.</summary>
    public const i32 MaxTriangles = 128;

    /// <summary>
    /// What fits the 8 bits of a drawn index that name a meshlet's vertex. Triangles and distinct vertices together stay
    /// within it, which leaves room for a first corner per triangle.
    /// </summary>
    public const i32 MaxVertices = 256;

    /// <summary>A cone that never culls: no view direction lies this far along an axis.</summary>
    private const f32 NoCone = 2f;

    private const i32 Unused = -1, Unplaced = MaxVertices;

    private readonly Vector3[] _positions;
    private readonly i32[] _places; // Per vertex, its place in the meshlet being added.
    private readonly List<u32> _distinct = new(MaxVertices);
    private readonly List<CookedMeshlet> _meshlets = [];
    private readonly List<u32> _vertices = [], _triangles = [];

    public MeshletPacker(Vector3[] positions)
    {
        _positions = positions;
        _places = new i32[positions.Length];
        Array.Fill(_places, Unused);
    }

    /// <summary>
    /// Adds a meshlet and returns it, valid until the next one. It is drawn at any distance unless the caller fills in
    /// its level.
    /// </summary>
    /// <param name="corners">Triangle list of the mesh's vertices. Its triangles may get turned.</param>
    public ref CookedMeshlet Add(Span<u32> corners)
    {
        var triangles = corners.Length / 3;
        var firstVertex = _vertices.Count;
        foreach (var vertex in corners)
        {
            if (_places[vertex] != Unused) continue;
            _places[vertex] = Unplaced;
            _distinct.Add(vertex);
        }

        if (triangles is 0 or > MaxTriangles || triangles + _distinct.Count > MaxVertices)
            throw new ArgumentException($"{triangles} triangles with {_distinct.Count} vertices don't fit a meshlet.", nameof(corners));

        // Turn each triangle so that it starts at a vertex no other one starts at, which then gets its place. Where all
        // three are taken, its first vertex appears again.
        for (var t = 0; t < triangles; t++)
        {
            var triangle = corners.Slice(t * 3, 3);
            for (var turn = 0; turn < 2 && _places[triangle[0]] != Unplaced; turn++)
                (triangle[0], triangle[1], triangle[2]) = (triangle[1], triangle[2], triangle[0]);
            if (_places[triangle[0]] == Unplaced) _places[triangle[0]] = t;
            _vertices.Add(triangle[0]);
        }

        foreach (var vertex in _distinct)
        {
            if (_places[vertex] != Unplaced) continue;
            _places[vertex] = _vertices.Count - firstVertex;
            _vertices.Add(vertex);
        }

        var firstTriangle = _triangles.Count;
        for (var t = 0; t < triangles; t++)
            _triangles.Add((u32)(t | _places[corners[t * 3 + 1]] << 8 | _places[corners[t * 3 + 2]] << 16));

        foreach (var vertex in _distinct) _places[vertex] = Unused;
        _distinct.Clear();

        var (center, radius, _) = Bounds(_positions, corners);
        var (axis, cutoff) = NormalCone(corners);
        _meshlets.Add(new CookedMeshlet
        {
            Center = center,
            Radius = radius,
            ConeAxis = axis,
            ConeCutoff = cutoff,
            FirstVertex = (u32)firstVertex,
            FirstTriangle = (u32)firstTriangle,
            TriangleCount = (u32)triangles,
            LodCenter = center,
            LodRadius = radius,
            ParentCenter = center,
            ParentRadius = radius,
            ParentError = CookedMeshlet.NeverReplaced,
        });
        return ref CollectionsMarshal.AsSpan(_meshlets)[^1];
    }

    /// <param name="indices">The original triangles.</param>
    /// <param name="splitAt">A meshlet no run reaches across.</param>
    public MeshletMesh Finish(ReadOnlySpan<u32> indices, i32 splitAt = 0)
    {
        var meshlets = _meshlets.ToArray();
        var (center, radius, halfExtents) = Bounds(_positions, indices);
        return new MeshletMesh(meshlets, [.. Runs(meshlets, splitAt)], [.. _vertices], [.. _triangles],
            (u32)indices.Length / 3, center, radius, halfExtents);
    }

    private static List<CookedMeshletRun> Runs(ReadOnlySpan<CookedMeshlet> meshlets, i32 splitAt)
    {
        List<CookedMeshletRun> runs = [];
        for (var first = 0; first < meshlets.Length;)
        {
            var end = first + 1;
            while (end < meshlets.Length && end != splitAt && end - first < CookedMeshletRun.MaxMeshlets &&
                   meshlets[end].Level == meshlets[first].Level) end++;
            runs.Add(Run(meshlets[first..end], (u32)first));
            first = end;
        }

        return runs;
    }

    private static CookedMeshletRun Run(ReadOnlySpan<CookedMeshlet> meshlets, u32 first)
    {
        var (min, max) = (new Vector3(f32.PositiveInfinity), new Vector3(f32.NegativeInfinity));
        foreach (ref readonly var meshlet in meshlets)
        {
            min = Vector3.Min(min, Vector3.Min(meshlet.Center - new Vector3(meshlet.Radius),
                meshlet.ParentCenter - new Vector3(meshlet.ParentRadius)));
            max = Vector3.Max(max, Vector3.Max(meshlet.Center + new Vector3(meshlet.Radius),
                meshlet.ParentCenter + new Vector3(meshlet.ParentRadius)));
        }

        var run = new CookedMeshletRun
        {
            Center = (min + max) / 2, FirstMeshlet = first, MeshletCount = (u32)meshlets.Length, MinError = f32.MaxValue,
        };
        foreach (ref readonly var meshlet in meshlets)
        {
            run.Radius = MathF.Max(run.Radius, MathF.Max(Vector3.Distance(run.Center, meshlet.Center) + meshlet.Radius,
                Vector3.Distance(run.Center, meshlet.ParentCenter) + meshlet.ParentRadius));
            run.MinError = MathF.Min(run.MinError, meshlet.Error);
            run.MaxParentError = MathF.Max(run.MaxParentError, meshlet.ParentError);
        }

        return run;
    }

    /// <summary>A sphere around the vertices used, centred on their box, and that box.</summary>
    private static (Vector3 Center, f32 Radius, Vector3 HalfExtents) Bounds(ReadOnlySpan<Vector3> positions,
        ReadOnlySpan<u32> indices)
    {
        var (min, max) = (new Vector3(f32.PositiveInfinity), new Vector3(f32.NegativeInfinity));
        foreach (var index in indices)
            (min, max) = (Vector3.Min(min, positions[(i32)index]), Vector3.Max(max, positions[(i32)index]));

        var center = (min + max) / 2;
        var radiusSquared = 0f;
        foreach (var index in indices)
            radiusSquared = MathF.Max(radiusSquared, Vector3.DistanceSquared(center, positions[(i32)index]));
        return (center, MathF.Sqrt(radiusSquared), (max - min) / 2);
    }

    /// <summary>
    /// The mean of the triangles' normals and the sine of the widest angle any makes with it. All triangles face away
    /// from a view direction (toward the surface) whose cosine with the axis is at least that.
    /// </summary>
    [SkipLocalsInit]
    private (Vector3 Axis, f32 Cutoff) NormalCone(ReadOnlySpan<u32> corners)
    {
        Span<Vector3> normals = stackalloc Vector3[MaxTriangles];
        var count = 0;
        var sum = Vector3.Zero;
        for (var i = 0; i < corners.Length; i += 3)
        {
            var a = _positions[corners[i]];
            var normal = Vector3.Cross(_positions[corners[i + 1]] - a, _positions[corners[i + 2]] - a);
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
}
