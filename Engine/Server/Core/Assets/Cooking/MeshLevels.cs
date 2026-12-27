using System.Numerics;
using Ajiva.Native;
using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>
/// Cuts a mesh into meshlets and makes its coarser levels (see <see cref="CookedMeshlet"/>), through the native
/// <c>ajiva_meshopt</c> library (meshoptimizer). All levels use the vertices of the original.
/// </summary>
public static unsafe class MeshLevels
{
    /// <param name="Mesh">Its first meshlets are the coarse ones.</param>
    /// <param name="DetailMeshlet">The first of the other meshlets, or the number of meshlets.</param>
    /// <param name="CoarseError">The error of the finest that can be drawn of the coarse meshlets alone.</param>
    public sealed record Result(MeshletMesh Mesh, i32 DetailMeshlet, f32 CoarseError);

    // Share of a mesh's triangles that the coarse part aims for, and the most that is still worth a part of its own.
    private const f32 CoarseShare = 0.125f, MostCoarseShare = 0.35f;

    // Simplifying a flat patch has no error at all. Giving it some keeps the original for a view that allows none.
    private const f32 LeastErrorPerRadius = 1e-7f;

    private const i32 AttributeFloats = 7; // Normal and two sets of texture coordinates.

    private static readonly Lazy<bool> AbiChecked = new(() => MeshOpt.AbiVersionOfLibrary() == MeshOpt.AbiVersion
        ? true
        : throw new InvalidOperationException($"{MeshOpt.Library} has ABI version {MeshOpt.AbiVersionOfLibrary()}, " +
            $"expected {MeshOpt.AbiVersion}. Rebuild it with Engine/Native/build.cs."));

    /// <param name="mesh">Its indices must lie within its vertices.</param>
    /// <param name="split">Whether to look for a coarse part.</param>
    public static Result Build(MeshSource mesh, bool split = false)
    {
        _ = AbiChecked.Value;
        // A copy of the first set would only make its errors count twice.
        var hasSecondSet = mesh.TexCoords1 is { } second && !second.AsSpan().SequenceEqual(mesh.TexCoords0);
        var attributes = new f32[mesh.Positions.Length * AttributeFloats];
        for (var v = 0; v < mesh.Positions.Length; v++)
        {
            var target = attributes.AsSpan(v * AttributeFloats);
            mesh.Normals?[v].CopyTo(target);
            mesh.TexCoords0?[v].CopyTo(target[3..]);
            if (hasSecondSet) mesh.TexCoords1![v].CopyTo(target[5..]);
        }

        MeshOpt.Hierarchy* hierarchy;
        fixed (Vector3* positions = mesh.Positions)
        fixed (f32* attributePointer = attributes)
        fixed (u32* indices = mesh.Indices)
            hierarchy = MeshOpt.BuildHierarchy(positions, attributePointer, (u32)mesh.Positions.Length, indices,
                (u32)mesh.Indices.Length, MeshletPacker.MaxTriangles);
        try
        {
            return Pack(mesh, new ReadOnlySpan<MeshOpt.Group>(hierarchy->Groups, (i32)hierarchy->GroupCount),
                new ReadOnlySpan<MeshOpt.Cluster>(hierarchy->Clusters, (i32)hierarchy->ClusterCount),
                new ReadOnlySpan<u32>(hierarchy->Indices, (i32)hierarchy->IndexCount), split);
        }
        finally
        {
            MeshOpt.FreeHierarchy(hierarchy);
        }
    }

    private static Result Pack(MeshSource mesh, ReadOnlySpan<MeshOpt.Group> groups,
        ReadOnlySpan<MeshOpt.Cluster> clusters, ReadOnlySpan<u32> indices, bool split)
    {
        var bounds = Nest(groups, clusters, mesh.DetailWorth);
        var coarseError = split ? CoarseError(bounds, clusters, mesh.Indices.Length) : 0;
        var packer = new MeshletPacker(mesh.Positions);
        var detailMeshlet = 0;
        // Coarse levels first, each in the order of its groups, which lie near each other.
        foreach (var coarse in (ReadOnlySpan<bool>)[true, false])
        {
            for (var end = clusters.Length; end > 0;)
            {
                var level = groups[(i32)clusters[end - 1].Group].Level;
                var first = end;
                while (first > 0 && groups[(i32)clusters[first - 1].Group].Level == level) first--;
                foreach (ref readonly var cluster in clusters[first..end])
                {
                    var group = bounds[cluster.Group];
                    if ((coarseError == 0 || group.Error > coarseError) != coarse) continue;
                    ref var meshlet = ref packer.Add(indices.Slice((i32)cluster.FirstIndex, (i32)cluster.IndexCount).ToArray());
                    (meshlet.Level, meshlet.ParentCenter, meshlet.ParentRadius, meshlet.ParentError) =
                        (level, group.Center, group.Radius, group.Error);
                    if (cluster.Refined >= 0)
                        (meshlet.LodCenter, meshlet.LodRadius, meshlet.Error) = bounds[cluster.Refined];
                    if (coarse) detailMeshlet++;
                }

                end = first;
            }
        }

        return new Result(packer.Finish(mesh.Indices, detailMeshlet), detailMeshlet, coarseError);
    }

    /// <summary>
    /// The groups' spheres and errors, corrected for rounding: each holds the spheres of the groups it was made from
    /// and has at least their errors. Otherwise a view could draw both a patch and what replaces it.
    /// </summary>
    private static (Vector3 Center, f32 Radius, f32 Error)[] Nest(ReadOnlySpan<MeshOpt.Group> groups,
        ReadOnlySpan<MeshOpt.Cluster> clusters, f32 worth)
    {
        var bounds = new (Vector3 Center, f32 Radius, f32 Error)[groups.Length];
        for (var i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            bounds[i] = (group.Center, group.Radius, group.Error == f32.MaxValue
                ? CookedMeshlet.NeverReplaced
                : MathF.Max(group.Error * worth, group.Radius * LeastErrorPerRadius));
        }

        // A group comes after those it was made from.
        foreach (var cluster in clusters)
        {
            if (cluster.Refined < 0) continue;
            var inner = bounds[cluster.Refined];
            ref var outer = ref bounds[cluster.Group];
            outer.Radius = MathF.Max(outer.Radius, (Vector3.Distance(outer.Center, inner.Center) + inner.Radius) * (1 + 1e-6f));
            outer.Error = MathF.Max(outer.Error, inner.Error);
        }

        return bounds;
    }

    /// <summary>
    /// The least error that leaves only a <see cref="CoarseShare"/> of the triangles to groups above it, or 0 if there
    /// is no useful one.
    /// </summary>
    private static f32 CoarseError((Vector3 Center, f32 Radius, f32 Error)[] bounds,
        ReadOnlySpan<MeshOpt.Cluster> clusters, i32 originalIndices)
    {
        var corners = new i64[bounds.Length];
        foreach (var cluster in clusters) corners[cluster.Group] += cluster.IndexCount;
        i64 above = 0;
        foreach (var group in Enumerable.Range(0, bounds.Length).OrderByDescending(group => bounds[group].Error))
        {
            var error = bounds[group].Error;
            if (above > originalIndices * CoarseShare && error < CookedMeshlet.NeverReplaced)
                return above <= originalIndices * MostCoarseShare ? error : 0;
            above += corners[group];
        }

        return 0;
    }
}
