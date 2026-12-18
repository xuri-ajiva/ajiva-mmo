using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Forward+ prepass, one sample per pixel: depth and the ids picking reads, with the alpha test. Transparency, gizmos
/// and picking test against this depth; the multisampled lit pass keeps its own.
/// </summary>
/// <remarks>
/// Groups 1 and 2 bind the material bind groups of <see cref="PbrGBufferShader"/>: the bindings used here have the same
/// numbers there (material uniform 0; sampler 0, base color 1). Group 0 binds <see cref="PbrForwardShader"/>'s scene
/// uniform buffer, so <see cref="SceneUniform"/> must keep its layout.
/// </remarks>
[GenerateShader]
public partial class PbrDepthPrepassShader
{
    public partial struct SceneUniform(
        mat4 view,
        mat4 projection,
        vec3 cameraPosition,
        f32 time,
        vec3 ambientColor,
        u32 lightCount,
        uvec3 clusterCounts,
        f32 sliceNear,
        vec2 viewportSize,
        f32 sliceFar,
        u32 padding0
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
        vec2 texCoord1,
        u32 objectId,
        u32 instanceId
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(1), BindingMode(BindingType.Uniform)]
    private PbrMaterialUniform ubMaterial;

    [Group(2), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    [Group(2)] private readonly texture_2d<f32> uBaseColorTexture = null!;

    [VertexShader]
    public Varyings vs_main(Attributes a, Instance i, [Builtin("instance_index")] u32 iId)
    {
        var instanceTransform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
        var clipPos = ubScene.Projection * ubScene.View * instanceTransform * vec4(a.Position, 1.0f);
        return new Varyings(clipPos, a.Tex0Coord, a.Tex1Coord, ubMaterial.ObjectId, iId);
    }

    [FragmentShader]
    public uvec2 fs_main(Varyings v)
    {
        const u32 TEX_BASECOLOR = 1u;
        var flags = ubMaterial.TextureFlags;
        if (ubMaterial.AlphaMode == 1u /* Mask */)
        {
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

        return vec2u(v.ObjectId, v.InstanceId);
    }
}
