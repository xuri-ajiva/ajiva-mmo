using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Second step of drawing a view's meshlets: lists those of each chunk from <see cref="InstanceCullShader"/> that have
/// the right level of detail, are in view and don't show only their back, and counts their triangles per bucket. Those
/// last frame's depth hides are set aside for <see cref="HiddenMeshletShader"/>, which looks again once this frame has
/// a depth.
/// </summary>
[GenerateShader]
[WgslImport(typeof(ViewUniforms))]
[WgslImport(typeof(Meshlet))]
[WgslImport(typeof(MeshletsBuffer))]
[WgslImport(typeof(SceneInstance))]
[WgslImport(typeof(InstancesBuffer))]
[WgslImport(typeof(Chunk))]
[WgslImport(typeof(ChunksBuffer))]
[WgslImport(typeof(VisibleMeshlet))]
[WgslImport(typeof(VisibleMeshletsBuffer))]
[WgslImport(typeof(HiddenMeshlet))]
[WgslImport(typeof(HiddenMeshletsBuffer))]
[WgslImport(typeof(Occluders))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(CullCommon))]
[WgslImport(typeof(OcclusionCommon))]
public partial class MeshletCullShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ViewUniforms ubView;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ChunksBuffer chunks;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private InstancesBuffer instances;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletsBuffer meshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer counts;

    [Group(0), BindingMode(BindingType.Storage)]
    private HiddenMeshletsBuffer hiddenMeshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer hiddenDispatch;

    [Group(0), BindingMode(BindingType.Uniform)]
    private Occluders ubOccluders;

    [Group(0)] private readonly texture_2d<f32> uDepthPyramid = null!;

    /// <summary>
    /// Whether every triangle faces away. Tested in object space, where the cone's angles hold whatever the instance's
    /// scale; facing only flips where the transform mirrors, and those are never culled.
    /// </summary>
    private bool ShowsOnlyBack(mat4 transform, Meshlet meshlet)
    {
        var x = vec4(transform[0]).xyz;
        var y = vec4(transform[1]).xyz;
        var z = vec4(transform[2]).xyz;
        var determinant = dot(x, cross(y, z));
        if (determinant <= 0.0f)
        {
            return false;
        }

        // The inverse of the upper 3x3, applied to the eye's offset or direction.
        var world = ubView.Eye.xyz - vec4(transform[3]).xyz * ubView.Eye.w;
        var eye = vec3f(dot(cross(y, z), world), dot(cross(z, x), world), dot(cross(x, y), world)) / determinant;
        if (ubView.Eye.w == 0.0f)
        {
            return dot(eye, meshlet.ConeAxis) >= meshlet.ConeCutoff * length(eye);
        }

        var toMeshlet = meshlet.Center - eye;
        return dot(toMeshlet, meshlet.ConeAxis) >= meshlet.ConeCutoff * length(toMeshlet) + meshlet.Radius;
    }

    /// <summary>
    /// Whether the errors of its own group go unseen, but not those of the group that would replace it. All meshlets of
    /// a group and those made from it test the same sphere and error, so they agree.
    /// </summary>
    private bool HasRightLevel(mat4 transform, Meshlet meshlet, f32 allowedError)
    {
        if (allowedError >= 0.0f)
        {
            return meshlet.Error <= allowedError && allowedError < meshlet.ParentError;
        }

        var scale = ShaderCommon.WorldSphere(transform, meshlet.LodCenter, 1.0f).w;
        var own = ShaderCommon.WorldSphere(transform, meshlet.LodCenter, meshlet.LodRadius);
        var parent = ShaderCommon.WorldSphere(transform, meshlet.ParentCenter, meshlet.ParentRadius);
        return CullCommon.Unseen(ubView, own, meshlet.Error * scale) &&
               !CullCommon.Unseen(ubView, parent, meshlet.ParentError * scale);
    }

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("local_invocation_index")] u32 local)
    {
        const u32 rowLength = 256u;
        const u32 doubleSided = 2147483648u;
        const u32 firstBucketCount = 4u;
        var index = group.y * rowLength + group.x;
        if (index < min(atomicLoad(ref counts.Items[0]), ubView.ChunkCapacity))
        {
            var chunk = chunks.Items[index];
            if (local < chunk.MeshletCount)
            {
                var meshlet = meshlets.Items[chunk.FirstMeshlet + local];
                var i = instances.Items[chunk.Instance];
                var transform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
                var sphere = ShaderCommon.WorldSphere(transform, meshlet.Center, meshlet.Radius);
                if (HasRightLevel(transform, meshlet, chunk.AllowedError) && CullCommon.InView(ubView, sphere) &&
                    ((chunk.Bucket & doubleSided) != 0u || !ShowsOnlyBack(transform, meshlet)))
                {
                    if (OcclusionCommon.IsHidden(ubOccluders, uDepthPyramid, sphere))
                    {
                        var place = atomicAdd(ref hiddenDispatch.Items[3], 1u);
                        if (place < arrayLength(ref hiddenMeshlets.Items))
                        {
                            hiddenMeshlets.Items[place] = new HiddenMeshlet(chunk.Instance, chunk.FirstMeshlet + local,
                                chunk.Bucket);
                            atomicMax(ref hiddenDispatch.Items[1], place / (rowLength * 64u) + 1u);
                        }
                    }
                    else
                    {
                        var slot = atomicAdd(ref counts.Items[1], 1u);
                        if (slot < ubView.MeshletCapacity)
                        {
                            var bucket = chunk.Bucket & (doubleSided - 1u);
                            var triangle = atomicAdd(ref counts.Items[firstBucketCount + bucket], meshlet.TriangleCount);
                            visibleMeshlets.Items[slot] = new VisibleMeshlet(chunk.Instance, meshlet.FirstVertex,
                                meshlet.FirstTriangle, meshlet.TriangleCount, bucket, triangle,
                                meshlet.Level);
                        }
                    }
                }
            }
        }
    }
}
