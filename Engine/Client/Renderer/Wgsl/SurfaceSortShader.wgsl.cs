using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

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
[WgslImport(typeof(VisibleMeshlet))]
[WgslImport(typeof(VisibleMeshletsBuffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(SurfaceWork))]
[WgslImport(typeof(SurfaceWorkBuffer))]
public partial class SurfaceSortShader
{
    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private SurfaceWorkBuffer unsorted;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer totals;

    [Group(0), BindingMode(BindingType.Storage)]
    private SurfaceWorkBuffer sorted;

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
