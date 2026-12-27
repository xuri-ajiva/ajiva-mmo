using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value
#pragma warning disable CS0169 // Field is never used: group 1 has to declare all of PbrPipeline.SceneDataLayout

/// <summary>
/// Brings the visibility buffer's first sample to the single-sampled targets that transparency, gizmos, picking and
/// screen-space effects read: depth, and the object and instance ids.
/// </summary>
[GenerateShader]
[WgslImport(typeof(PbrMaterial))]
[WgslImport(typeof(MaterialsBuffer))]
[WgslImport(typeof(SceneInstance))]
[WgslImport(typeof(InstancesBuffer))]
[WgslImport(typeof(VisibleMeshlet))]
[WgslImport(typeof(VisibleMeshletsBuffer))]
[WgslImport(typeof(MeshletDataBuffer))]
[WgslImport(typeof(MeshVertex))]
[WgslImport(typeof(VerticesBuffer))]
[WgslImport(typeof(TileUniforms))]
public partial class VisibilityResolveShader
{
    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    public partial struct ResolveTargets(
        uvec2 objectAndInstanceId,
        [Builtin("frag_depth")] f32 depth
    );

    [Group(0)] private readonly texture_multisampled_2d<u32> uVisibility = null!;
    [Group(0)] private readonly texture_depth_multisampled_2d uDepth = null!;

    [Group(0), BindingMode(BindingType.Uniform)]
    private TileUniforms ub;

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
        var pixel = vec2u(v.Position.xy) * ub.TexelsAcross;
        var at = pixel;
        var nearestSample = 0u;
        var nearest = textureLoad(uDepth, pixel, 0u);
        if (ub.TexelsAcross > 1u)
        {
            // The nearest thing in the pixel, so that a thin hair isn't blurred along with what is behind it.
            for (var i = 0u; i < ub.TexelsAcross * ub.TexelsAcross * 4u; i++)
            {
                var place = pixel + vec2u((i / 4u) % ub.TexelsAcross, i / 4u / ub.TexelsAcross);
                var depth = textureLoad(uDepth, place, i % 4u);
                if (depth > nearest)
                {
                    nearest = depth;
                    at = place;
                    nearestSample = i % 4u;
                }
            }
        }

        var texel = textureLoad(uVisibility, at, nearestSample);
        var id = (texel.r << 16) | texel.g;
        if (id == 0u)
        {
            return new ResolveTargets(vec2u(0u, 0u), 0.0f);
        }

        var instance = instances.Items[visibleMeshlets.Items[(id - 1u) >> 8].Instance];
        return new ResolveTargets(vec2u(materials.Items[instance.MaterialIndex].ObjectId, instance.IndexInDraw),
            nearest);
    }
}
