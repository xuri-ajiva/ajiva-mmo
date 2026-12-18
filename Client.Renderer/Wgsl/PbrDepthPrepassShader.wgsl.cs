using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Forward+ prepass, one sample per pixel: depth, the ids picking reads, and the world normal (normal map applied,
/// encoded as in the G-buffer), with the alpha test. Transparency, gizmos and picking test against this depth; the
/// multisampled lit pass keeps its own. The normals are for screen-space effects such as ambient occlusion.
/// </summary>
/// <remarks>
/// Groups 1 and 2 bind the material bind groups of <see cref="PbrGBufferShader"/>: the bindings used here have the same
/// numbers there (material uniform 0; sampler 0, base color 1, normal 2). Group 0 binds <see cref="PbrForwardShader"/>'s scene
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
        vec3 worldNormal,
        vec3 worldTangent,
        vec3 worldBitangent,
        u32 objectId,
        u32 instanceId
    );

    public partial struct PrepassTargets(
        vec4 worldNormal,
        uvec2 objectAndInstanceId
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(1), BindingMode(BindingType.Uniform)]
    private PbrMaterialUniform ubMaterial;

    [Group(2), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    [Group(2)] private readonly texture_2d<f32> uBaseColorTexture = null!;
    [Group(2)] private readonly texture_2d<f32> uNormalTexture = null!;

    private static vec2 UvFor(u32 flags, u32 textureBit, vec2 uv0, vec2 uv1)
    {
        if ((flags & (textureBit * 256u)) != 0u)
        {
            return uv1;
        }

        return uv0;
    }

    [VertexShader]
    public Varyings vs_main(Attributes a, Instance i, [Builtin("instance_index")] u32 iId)
    {
        var instanceTransform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
        var clipPos = ubScene.Projection * ubScene.View * instanceTransform * vec4(a.Position, 1.0f);

        // Upper 3x3 of the model matrix; right for rotation and uniform scale only.
        var normalMatrix = mat3x3f(vec4(instanceTransform[0]).xyz, vec4(instanceTransform[1]).xyz,
            vec4(instanceTransform[2]).xyz);
        var worldN = normalize(normalMatrix * a.Normal);
        var worldT = normalize(normalMatrix * a.Tangent.xyz);
        var worldB = normalize(cross(worldN, worldT) * a.Tangent.w);
        return new Varyings(clipPos, a.Tex0Coord, a.Tex1Coord, worldN, worldT, worldB, ubMaterial.ObjectId, iId);
    }

    [FragmentShader]
    public PrepassTargets fs_main(Varyings v, [Builtin("front_facing")] bool frontFacing)
    {
        const u32 TEX_BASECOLOR = 1u;
        const u32 TEX_NORMAL = 2u;
        var flags = ubMaterial.TextureFlags;
        if (ubMaterial.AlphaMode == 1u /* Mask */)
        {
            var alpha = ubMaterial.BaseColorFactor.a;
            if ((flags & TEX_BASECOLOR) != 0u)
            {
                alpha = alpha *
                        textureSample(uBaseColorTexture, uSampler, UvFor(flags, TEX_BASECOLOR, v.TexCoord0, v.TexCoord1)).a;
            }

            if (alpha < ubMaterial.AlphaCutoff)
            {
                discard();
            }
        }

        var N = normalize(v.WorldNormal);
        if ((flags & TEX_NORMAL) != 0u)
        {
            // Only X and Y are read (BC5 stores nothing else); Z is rebuilt from the unit length.
            var xy = textureSample(uNormalTexture, uSampler, UvFor(flags, TEX_NORMAL, v.TexCoord0, v.TexCoord1)).xy *
                     2.0f - 1.0f;
            var z = sqrt(clamp(1.0f - dot(xy, xy), 0.0f, 1.0f));
            var tbn = mat3x3f(normalize(v.WorldTangent), normalize(v.WorldBitangent), N);
            N = normalize(tbn * vec3(xy * ubMaterial.NormalScale, z));
        }

        // Only double-sided materials draw back faces; those face the other way.
        if (!frontFacing)
        {
            N = -N;
        }

        return new PrepassTargets(vec4(N * 0.5f + 0.5f, 1.0f), vec2u(v.ObjectId, v.InstanceId));
    }
}
