using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Renders opaque meshes into one shadow map, a cascade of the sun or a cube face of a point light: depth only, with the
/// alpha test of masked materials. Transparent ones go into a map of their own, which takes the fragment shader's color.
/// Casters between the sun and a cascade's near plane are clamped onto it (pancaking), so they still cast shadows
/// although the cascade's depth range only holds what it covers.
/// </summary>
/// <remarks>
/// Groups 1 and 2 bind the scene buffers and material textures of <see cref="PbrGBufferShader"/>: the bindings used here
/// have the same numbers there (sampler 0, base color 1).
/// </remarks>
[GenerateShader]
public partial class ShadowDepthShader
{
    public partial struct CasterUniforms(
        mat4 lightViewProjection,
        // Smaller clip depths are raised to this: 0 for the orthographic cascades. A perspective view needs a value below
        // all depths, as there it would bend triangles that reach past the far plane.
        f32 leastDepth,
        u32 padding0,
        u32 padding1,
        u32 padding2
    );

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

    /// <summary>The layout of <see cref="Client.Renderer.Resources.SceneVertex"/>; floats, because WGSL aligns vectors.</summary>
    public partial struct Vertex(
        f32 positionX,
        f32 positionY,
        f32 positionZ,
        f32 tex0CoordX,
        f32 tex0CoordY,
        f32 tex1CoordX,
        f32 tex1CoordY,
        f32 normalX,
        f32 normalY,
        f32 normalZ,
        f32 tangentX,
        f32 tangentY,
        f32 tangentZ,
        f32 tangentW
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

    public partial struct VerticesBuffer(
        Vertex[] items
    );

    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec2 texCoord0,
        vec2 texCoord1,
        u32 materialIndex
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private CasterUniforms ubCaster;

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

    [Group(2), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    [Group(2)] private readonly texture_2d<f32> uBaseColorTexture = null!;

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 index)
    {
        // See MeshletIndexShader for what an index holds.
        var meshlet = visibleMeshlets.Items[index >> 8];
        var i = instances.Items[meshlet.Instance];
        var a = vertices.Items[meshletData.Items[meshlet.FirstVertex + (index & 255u)]];
        var instanceTransform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
        var clip = ubCaster.LightViewProjection * instanceTransform * vec4(a.PositionX, a.PositionY, a.PositionZ, 1.0f);
        return new Varyings(vec4(clip.x, clip.y, max(clip.z, ubCaster.LeastDepth), clip.w), vec2(a.Tex0CoordX, a.Tex0CoordY), vec2(a.Tex1CoordX, a.Tex1CoordY),
            i.MaterialIndex);
    }

    /// <returns>
    /// For transparent materials: the share of light let through in rgb, to be multiplied with that of others, and the
    /// height above the map's far end in alpha, of which the highest counts. Passes without a color target ignore it.
    /// </returns>
    [FragmentShader]
    public vec4 fs_main(Varyings v)
    {
        const u32 TEX_BASECOLOR = 1u;
        var material = materials.Items[v.MaterialIndex];
        var uv = v.TexCoord0;
        if ((material.TextureFlags & (TEX_BASECOLOR * 256u)) != 0u)
        {
            uv = v.TexCoord1;
        }

        // Sampled before any branch on the material: WGSL allows derivatives only where control flow is uniform.
        var texel = textureSample(uBaseColorTexture, uSampler, uv);
        var baseColor = material.BaseColorFactor;
        if ((material.TextureFlags & TEX_BASECOLOR) != 0u)
        {
            baseColor = baseColor * texel;
        }

        if (material.AlphaMode == 1u /* Mask */ && baseColor.a < material.AlphaCutoff)
        {
            discard();
        }

        // Opacity says how much light is kept back, not how it is colored. Glass tints it fully from half opacity on.
        var opacity = clamp(baseColor.a, 0.0f, 1.0f);
        var tint = mix(vec3(1.0f), clamp(baseColor.rgb, vec3(0.0f), vec3(1.0f)), min(opacity * 2.0f, 1.0f));
        return vec4(tint * (1.0f - opacity), 1.0f - v.Position.z);
    }
}
