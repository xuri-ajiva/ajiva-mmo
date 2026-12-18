using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Renders opaque meshes into one shadow cascade: depth only, with the alpha test of masked materials. Casters between
/// the light and the cascade's near plane are clamped onto it (pancaking), so they still cast shadows although the
/// cascade's depth range only holds what it covers.
/// </summary>
/// <remarks>
/// Groups 1 and 2 bind the material bind groups of <see cref="PbrGBufferShader"/>: the bindings used here have the same
/// numbers there (material uniform 0; sampler 0, base color 1). The vertex and instance attributes match
/// <see cref="PbrForwardShader"/>'s, whose vertex buffer layout the pipeline uses.
/// </remarks>
[GenerateShader]
public partial class ShadowDepthShader
{
    public partial struct CasterUniforms(
        mat4 lightViewProjection
    );

    public partial struct PbrMaterialUniform(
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

    public partial struct Attributes(
        vec3 position,
        vec2 tex0Coord,
        vec2 tex1Coord,
        vec3 normal,
        vec4 tangent
    );

    public partial struct Instance(
        vec4 transform0,
        vec4 transform1,
        vec4 transform2,
        vec4 transform3,
        vec4 highlightColor
    );

    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec2 texCoord0,
        vec2 texCoord1
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private CasterUniforms ubCaster;

    [Group(1), BindingMode(BindingType.Uniform)]
    private PbrMaterialUniform ubMaterial;

    [Group(2), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    [Group(2)] private readonly texture_2d<f32> uBaseColorTexture = null!;

    [VertexShader]
    public Varyings vs_main(Attributes a, Instance i)
    {
        var instanceTransform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
        var clip = ubCaster.LightViewProjection * instanceTransform * vec4(a.Position, 1.0f);
        // The projection is orthographic (w = 1), so clamping z moves the vertex onto the near plane and nothing else.
        return new Varyings(vec4(clip.x, clip.y, max(clip.z, 0.0f), clip.w), a.Tex0Coord, a.Tex1Coord);
    }

    [FragmentShader]
    public void fs_main(Varyings v)
    {
        const u32 TEX_BASECOLOR = 1u;
        if (ubMaterial.AlphaMode == 1u /* Mask */)
        {
            var flags = ubMaterial.TextureFlags;
            var alpha = ubMaterial.BaseColorFactor.a;
            if ((flags & TEX_BASECOLOR) != 0u)
            {
                var uv = v.TexCoord0;
                if ((flags & (TEX_BASECOLOR * 256u)) != 0u)
                {
                    uv = v.TexCoord1;
                }

                alpha = alpha * textureSample(uBaseColorTexture, uSampler, uv).a;
            }

            if (alpha < ubMaterial.AlphaCutoff)
            {
                discard();
            }
        }
    }
}
