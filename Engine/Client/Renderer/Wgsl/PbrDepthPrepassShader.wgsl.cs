using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Forward+ prepass, one sample per pixel: depth, the ids picking reads, the world normal (normal map applied,
/// encoded as in the G-buffer) and the roughness, with the alpha test. Transparency, gizmos and picking test against this depth; the
/// multisampled lit pass keeps its own. Normals and roughness are for screen-space effects such
/// as ambient occlusion and reflections.
/// </summary>
/// <remarks>
/// Groups 1 and 2 bind the scene buffers and material textures of <see cref="PbrGBufferShader"/>: the bindings used here
/// have the same numbers there (sampler 0, base color 1, normal 2, metallic and roughness 3). Group 0 binds <see cref="PbrForwardShader"/>'s scene
/// uniform buffer, so <see cref="SceneUniform"/> must keep its layout.
/// </remarks>
[GenerateShader]
[WgslImport(typeof(SceneUniform))]
[WgslImport(typeof(PbrMaterial))]
[WgslImport(typeof(MaterialsBuffer))]
[WgslImport(typeof(SceneInstance))]
[WgslImport(typeof(InstancesBuffer))]
[WgslImport(typeof(VisibleMeshlet))]
[WgslImport(typeof(VisibleMeshletsBuffer))]
[WgslImport(typeof(MeshletDataBuffer))]
[WgslImport(typeof(MeshVertex))]
[WgslImport(typeof(VerticesBuffer))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(PatternedSurface))]
[WgslImport(typeof(SurfacePatterns))]
public partial class PbrDepthPrepassShader
{
    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec3 worldPosition,
        vec2 texCoord0,
        vec2 texCoord1,
        vec3 worldNormal,
        vec3 worldTangent,
        vec3 worldBitangent,
        u32 materialIndex,
        u32 objectId,
        u32 instanceId
    );

    public partial struct PrepassTargets(
        vec4 worldNormal,
        uvec2 objectAndInstanceId,
        // Packed as in the G-buffer; only the roughness, in g, is evaluated.
        vec4 metallicRoughnessAO
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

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
    [Group(2)] private readonly texture_2d<f32> uNormalTexture = null!;
    // glTF packing: G roughness, B metallic.
    [Group(2)] private readonly texture_2d<f32> uMetallicRoughnessTexture = null!;

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 index)
    {
        // See MeshletIndexShader for what an index holds.
        var meshlet = visibleMeshlets.Items[index >> 8];
        var i = instances.Items[meshlet.Instance];
        var a = vertices.Items[meshletData.Items[meshlet.FirstVertex + (index & 255u)]];
        var instanceTransform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
        var worldPos = instanceTransform * vec4(a.PositionX, a.PositionY, a.PositionZ, 1.0f);
        var clipPos = ubScene.Projection * ubScene.View * worldPos;

        // Upper 3x3 of the model matrix; right for rotation and uniform scale only.
        var normalMatrix = mat3x3f(vec4(instanceTransform[0]).xyz, vec4(instanceTransform[1]).xyz,
            vec4(instanceTransform[2]).xyz);
        var worldN = normalize(normalMatrix * vec3(a.NormalX, a.NormalY, a.NormalZ));
        var worldT = normalize(normalMatrix * vec3(a.TangentX, a.TangentY, a.TangentZ));
        var worldB = normalize(cross(worldN, worldT) * a.TangentW);
        return new Varyings(clipPos, worldPos.xyz, vec2(a.Tex0CoordX, a.Tex0CoordY), vec2(a.Tex1CoordX, a.Tex1CoordY), worldN, worldT, worldB, i.MaterialIndex,
            materials.Items[i.MaterialIndex].ObjectId, i.IndexInDraw);
    }

    [FragmentShader]
    public PrepassTargets fs_main(Varyings v, [Builtin("front_facing")] bool frontFacing)
    {
        const u32 TEX_BASECOLOR = 1u;
        const u32 TEX_NORMAL = 2u;
        const u32 TEX_METALLIC_ROUGHNESS = 4u;
        var material = materials.Items[v.MaterialIndex];
        var flags = material.TextureFlags;

        // Derivatives first, while control flow is still uniform.
        var normalDx = dpdx(normalize(v.WorldNormal));
        var normalDy = dpdy(normalize(v.WorldNormal));
        var positionDx = dpdx(v.WorldPosition);
        var positionDy = dpdy(v.WorldPosition);

        // Sampled before any branch: WGSL allows derivatives only where control flow is uniform, which a material read
        // through a varying is not. Slots without a texture hold a small default.
        var baseColorTexel = textureSample(uBaseColorTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_BASECOLOR, v.TexCoord0, v.TexCoord1));
        var normalTexel = textureSample(uNormalTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_NORMAL, v.TexCoord0, v.TexCoord1));
        var metallicRoughnessTexel = textureSample(uMetallicRoughnessTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_METALLIC_ROUGHNESS, v.TexCoord0, v.TexCoord1));

        if (material.AlphaMode == 1u /* Mask */)
        {
            var alpha = material.BaseColorFactor.a;
            if ((flags & TEX_BASECOLOR) != 0u)
            {
                alpha = alpha * baseColorTexel.a;
            }

            if (alpha < material.AlphaCutoff)
            {
                discard();
            }
        }

        var pattern = SurfacePatterns.PatternAt(material.Pattern, material.PatternScale, material.Wetness, v.WorldPosition,
            normalize(v.WorldNormal), positionDx, positionDy, ubScene.CameraPosition - v.WorldPosition, false);
        var N = pattern.Normal;
        if ((flags & TEX_NORMAL) != 0u)
        {
            // Only X and Y are read (BC5 stores nothing else); Z is rebuilt from the unit length.
            var xy = normalTexel.xy * 2.0f - 1.0f;
            var z = sqrt(clamp(1.0f - dot(xy, xy), 0.0f, 1.0f));
            var tbn = mat3x3f(normalize(v.WorldTangent), normalize(v.WorldBitangent), N);
            N = normalize(tbn * vec3(xy * material.NormalScale, z));
        }

        // Only double-sided materials draw back faces; those face the other way.
        if (!frontFacing)
        {
            N = -N;
        }

        var roughness = material.RoughnessFactor * pattern.Roughness;
        if ((flags & TEX_METALLIC_ROUGHNESS) != 0u)
        {
            roughness = roughness * metallicRoughnessTexel.g;
        }

        roughness = ShaderCommon.FilterRoughness(clamp(roughness, 0.04f, 1.0f), dot(normalDx, normalDx) + dot(normalDy, normalDy));
        return new PrepassTargets(vec4(N * 0.5f + 0.5f, 1.0f), vec2u(v.ObjectId, v.InstanceId), vec4(0.0f, roughness, 1.0f, 1.0f));
    }
}
