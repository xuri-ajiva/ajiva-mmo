using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Last step before shading the visibility buffer: sorts the work of <see cref="SurfaceClassifyShader"/> into its
/// buckets' runs.
/// </summary>
[GenerateShader]
public partial class SurfaceSortShader
{
    /// <summary>The layout of <see cref="MeshletCullShader.VisibleMeshlet"/>.</summary>
    public partial struct VisibleMeshlet(
        u32 instance,
        u32 firstVertex,
        u32 firstTriangle,
        u32 triangleCount,
        u32 bucket,
        u32 triangleInBucket
    );

    public partial struct VisibleMeshletsBuffer(
        VisibleMeshlet[] items
    );

    /// <summary>
    /// Pixels to shade with one bucket: a tile, for every pixel whose main surface is the bucket's, or a single pixel's
    /// further surface.
    /// </summary>
    public partial struct Work(
        // Of the tile or pixel, y in the upper 16 bits.
        u32 position,
        // For a tile its bucket. For a pixel how many samples the surface covers, with the top bit set.
        u32 bucketOrCoverage,
        // For a pixel the surface's triangle.
        u32 id
    );

    public partial struct WorkBuffer(
        Work[] items
    );

    /// <summary>How much work is listed, then where each bucket's next entry goes.</summary>
    public partial struct WorkTotals(
        atomic<u32>[] items
    );

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private WorkBuffer unsorted;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private WorkTotals totals;

    [Group(0), BindingMode(BindingType.Storage)]
    private WorkBuffer sorted;

    [ComputeShader]
    [WorkgroupSize(256)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        if (id.x < atomicLoad(ref totals.Items[0]))
        {
            var work = unsorted.Items[id.x];
            var bucket = work.BucketOrCoverage;
            if (work.Id != 0u)
            {
                bucket = visibleMeshlets.Items[(work.Id - 1u) >> 8].Bucket;
            }

            var place = atomicAdd(ref totals.Items[bucket + 1u], 1u);
            sorted.Items[place] = work;
        }
    }
}
