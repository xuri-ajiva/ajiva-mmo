using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Looks again at the meshlets <see cref="MeshletCullShader"/> set aside, now against the depth of what this frame has
/// drawn so far, and lists those that came into view: they are drawn in a second phase.
/// </summary>
[GenerateShader]
[WgslImport(typeof(ViewUniforms))]
[WgslImport(typeof(Meshlet))]
[WgslImport(typeof(MeshletsBuffer))]
[WgslImport(typeof(SceneInstance))]
[WgslImport(typeof(InstancesBuffer))]
[WgslImport(typeof(HiddenMeshlet))]
[WgslImport(typeof(HiddenMeshletsBuffer))]
[WgslImport(typeof(VisibleMeshlet))]
[WgslImport(typeof(VisibleMeshletsBuffer))]
[WgslImport(typeof(Occluders))]
[WgslImport(typeof(U32Buffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(OcclusionCommon))]
public partial class HiddenMeshletShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ViewUniforms ubView;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private HiddenMeshletsBuffer hiddenMeshlets;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private U32Buffer hiddenDispatch;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private InstancesBuffer instances;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletsBuffer meshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer counts;

    [Group(0), BindingMode(BindingType.Uniform)]
    private Occluders ubOccluders;

    [Group(0)] private readonly texture_2d<f32> uDepthPyramid = null!;

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("local_invocation_index")] u32 local)
    {
        const u32 rowLength = 256u;
        const u32 doubleSided = 2147483648u;
        const u32 firstBucketCount = 4u;
        var index = (group.y * rowLength + group.x) * 64u + local;
        if (index < min(hiddenDispatch.Items[3], arrayLength(ref hiddenMeshlets.Items)))
        {
            var hidden = hiddenMeshlets.Items[index];
            var meshlet = meshlets.Items[hidden.Meshlet];
            var i = instances.Items[hidden.Instance];
            var transform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
            if (!OcclusionCommon.IsHidden(ubOccluders, uDepthPyramid, ShaderCommon.WorldSphere(transform, meshlet.Center, meshlet.Radius)))
            {
                var slot = atomicAdd(ref counts.Items[1], 1u);
                if (slot < ubView.MeshletCapacity)
                {
                    var bucket = hidden.Bucket & (doubleSided - 1u);
                    var triangle = atomicAdd(ref counts.Items[firstBucketCount + bucket], meshlet.TriangleCount);
                    visibleMeshlets.Items[slot] = new VisibleMeshlet(hidden.Instance, meshlet.FirstVertex,
                        meshlet.FirstTriangle, meshlet.TriangleCount, bucket, triangle, meshlet.Level);
                }
            }
        }
    }
}
