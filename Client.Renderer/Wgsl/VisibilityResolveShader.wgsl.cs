using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Brings the visibility buffer's first sample to the single-sampled targets that transparency, gizmos, picking and
/// screen-space effects read: depth, and the object and instance ids.
/// </summary>
[GenerateShader]
[WgslImport(typeof(MeshVertex))]
[WgslImport(typeof(VerticesBuffer))]
public partial class VisibilityResolveShader
{
    public partial struct PbrMaterial(
        vec4 baseColorFactor,
        f32 metallicFactor,
        f32 roughnessFactor,
        f32 occlusionStrength,
        u32 materialId,
        vec3 emissiveFactor,
        f32 normalScale,
        u32 textureFlags,
        f32 alphaCutoff,
        u32 alphaMode,
        u32 objectId
    );

    public partial struct Instance(
        vec4 transform0,
        vec4 transform1,
        vec4 transform2,
        vec4 transform3,
        vec4 highlightColor,
        u32 materialIndex,
        // Its place among the instances of its draw, for picking.
        u32 indexInDraw,
        u32 padding0,
        u32 padding1
    );

    public partial struct MaterialsBuffer(
        PbrMaterial[] items
    );

    public partial struct InstancesBuffer(
        Instance[] items
    );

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

    public partial struct MeshletDataBuffer(
        u32[] items
    );

    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    public partial struct ResolveTargets(
        uvec2 objectAndInstanceId,
        [Builtin("frag_depth")] f32 depth
    );

    [Group(0)] private readonly texture_multisampled_2d<u32> uVisibility = null!;
    [Group(0)] private readonly texture_depth_multisampled_2d uDepth = null!;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private MaterialsBuffer materials;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private InstancesBuffer instances;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletDataBuffer meshletData;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private VerticesBuffer vertices;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    [FragmentShader]
    public ResolveTargets fs_main(FullscreenVaryings v)
    {
        var pixel = vec2u(v.Position.xy);
        var texel = textureLoad(uVisibility, pixel, 0u);
        var id = (texel.r << 16) | texel.g;
        if (id == 0u)
        {
            return new ResolveTargets(vec2u(0u, 0u), 0.0f);
        }

        var instance = instances.Items[visibleMeshlets.Items[(id - 1u) >> 8].Instance];
        return new ResolveTargets(vec2u(materials.Items[instance.MaterialIndex].ObjectId, instance.IndexInDraw),
            textureLoad(uDepth, pixel, 0u));
    }
}
