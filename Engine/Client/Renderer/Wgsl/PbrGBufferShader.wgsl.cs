using System.Numerics;
using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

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
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(PatternedSurface))]
[WgslImport(typeof(SurfacePatterns))]
[WgslImport(typeof(SurfaceDebug))]
public partial class PbrGBufferShader
{
    public partial struct SceneUniform(
        mat4 view,
        mat4 projection,
        vec3 cameraPosition,
        f32 time,
        // Engine.Client.Renderer.SurfaceView
        u32 surfaceView,
        u32 padding0,
        u32 padding1,
        u32 padding2
    );

    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec4 worldPosition,
        vec2 texCoord0,
        vec2 texCoord1,
        vec3 worldNormal,
        vec3 worldTangent,
        vec3 worldBitangent,
        u32 materialIndex,
        u32 objectId,
        u32 instanceId,
        vec4 highlightColor,
        u32 index
    );

    public partial struct GBufferTargets(
        vec4 baseColorAlpha,
        vec4 worldNormal,
        vec4 metallicRoughnessAO,
        vec4 emissive,
        uvec2 objectAndInstanceId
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
    [Group(2)] private readonly texture_2d<f32> uEmissiveTexture = null!;
    // glTF packing: R occlusion. Often the same texture as uMetallicRoughnessTexture (ORM).
    [Group(2)] private readonly texture_2d<f32> uOcclusionTexture = null!;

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

        // Normal/Tangent transform (inverse transpose of upper 3x3 of model matrix)
        // Simplified: Assuming uniform scaling or no scaling for normal transform
        var normalMatrix = mat3x3f(vec4(instanceTransform[0]).xyz, vec4(instanceTransform[1]).xyz,
            vec4(instanceTransform[2]).xyz);

        var worldN = normalize(normalMatrix * vec3(a.NormalX, a.NormalY, a.NormalZ));
        var worldT = normalize(normalMatrix * vec3(a.TangentX, a.TangentY, a.TangentZ));
        // Calculate bitangent using cross product and tangent handedness (a.Tangent.w)
        var worldB = normalize(cross(worldN, worldT) * a.TangentW);

        return new Varyings(
            clipPos,
            worldPos,
            vec2(a.Tex0CoordX, a.Tex0CoordY),
            vec2(a.Tex1CoordX, a.Tex1CoordY),
            worldN,
            worldT,
            worldB,
            i.MaterialIndex,
            materials.Items[i.MaterialIndex].ObjectId,
            i.IndexInDraw,
            i.HighlightColor,
            index
        );
    }

    [FragmentShader]
    public GBufferTargets fs_main(Varyings v, [Builtin("front_facing")] bool frontFacing)
    {
        const u32 TEX_BASECOLOR = 1u;
        const u32 TEX_NORMAL = 2u;
        const u32 TEX_METALLIC_ROUGHNESS = 4u;
        const u32 TEX_EMISSIVE = 8u;
        const u32 TEX_OCCLUSION = 16u;
        var material = materials.Items[v.MaterialIndex];
        var flags = material.TextureFlags;
        var positionDx = dpdx(v.WorldPosition.xyz);
        var positionDy = dpdy(v.WorldPosition.xyz);

        // Sampled before any branch: WGSL allows derivatives only where control flow is uniform, which a material read
        // through a varying is not. Slots without a texture hold a small default.
        var baseColorTexel = textureSample(uBaseColorTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_BASECOLOR, v.TexCoord0, v.TexCoord1));
        var normalTexel = textureSample(uNormalTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_NORMAL, v.TexCoord0, v.TexCoord1));
        var metallicRoughnessTexel = textureSample(uMetallicRoughnessTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_METALLIC_ROUGHNESS, v.TexCoord0, v.TexCoord1));
        var emissiveTexel = textureSample(uEmissiveTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_EMISSIVE, v.TexCoord0, v.TexCoord1));
        var occlusionTexel = textureSample(uOcclusionTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_OCCLUSION, v.TexCoord0, v.TexCoord1));

        // --- Base Color & Alpha ---
        var baseColor = material.BaseColorFactor;
        var pattern = SurfacePatterns.PatternAt(material.Pattern, material.PatternScale, material.Wetness, v.WorldPosition.xyz,
            v.WorldNormal, positionDx, positionDy, ubScene.CameraPosition - v.WorldPosition.xyz, false);
        baseColor = vec4(baseColor.rgb * pattern.Color, baseColor.a);
        if (ShaderCommon.HasTexture(flags, TEX_BASECOLOR))
        {
            baseColor = baseColor * baseColorTexel;
        }

        // --- Alpha Testing ---
        if (material.AlphaMode == 1u /* Mask */)
        {
            if (baseColor.a < material.AlphaCutoff)
            {
                discard();
            }
        }

        // --- Normal Mapping ---
        var finalWorldNormal = pattern.Normal;
        if (ShaderCommon.HasTexture(flags, TEX_NORMAL))
        {
            // Only X and Y are read (BC5 stores nothing else); Z is rebuilt from the unit length.
            var xy = normalTexel.xy * 2.0f - 1.0f;
            var z = sqrt(clamp(1.0f - dot(xy, xy), 0.0f, 1.0f));
            var tangentNormal = vec3(xy * material.NormalScale, z);

            // Construct TBN matrix (Tangent, Bitangent, Normal)
            var tbn = mat3x3f(normalize(v.WorldTangent), normalize(v.WorldBitangent), normalize(pattern.Normal));
            // Transform tangent-space normal to world space
            finalWorldNormal = normalize(tbn * tangentNormal);
        }

        // Only double-sided materials draw back faces; those face the other way.
        if (!frontFacing)
        {
            finalWorldNormal = -finalWorldNormal;
        }

        // Encode normal for G-Buffer storage (0 to 1 range)
        var encodedNormal = finalWorldNormal * 0.5f + 0.5f;

        // --- Metallic, Roughness, Occlusion ---
        var metallic = material.MetallicFactor;
        var roughness = material.RoughnessFactor * pattern.Roughness;
        var ao = 1.0f;

        if (ShaderCommon.HasTexture(flags, TEX_METALLIC_ROUGHNESS))
        {
            roughness = roughness * metallicRoughnessTexel.g;
            metallic = metallic * metallicRoughnessTexel.b;
        }

        if (ShaderCommon.HasTexture(flags, TEX_OCCLUSION))
        {
            ao = 1.0f + material.OcclusionStrength * (occlusionTexel.r - 1.0f);
        }

        // Clamp values to valid ranges
        roughness = clamp(roughness, 0.04f, 1.0f); // Avoid pure black roughness
        metallic = clamp(metallic, 0.0f, 1.0f);
        ao = clamp(ao, 0.0f, 1.0f);

        // --- Emissive ---
        var emissive = material.EmissiveFactor;
        if (ShaderCommon.HasTexture(flags, TEX_EMISSIVE))
        {
            emissive = emissive * emissiveTexel.rgb;
        }

        if (ubScene.SurfaceView != 0u)
        {
            emissive = SurfaceDebug.Glow(ubScene.SurfaceView, visibleMeshlets.Items[v.Index >> 8], v.Index & 255u, flags,
                dot(normalize(v.WorldNormal), normalize(ubScene.CameraPosition - v.WorldPosition.xyz)));
            baseColor = vec4(vec3(0.0f), baseColor.a);
            metallic = 0.0f;
            roughness = 1.0f;
        }

        // Add highlight color to emissive for debugging/selection visualization
        emissive = emissive + v.HighlightColor.rgb * v.HighlightColor.a; // Modulate by highlight alpha

        // --- Output ---
        return new GBufferTargets(
            baseColor, // Base Color (RGB), Alpha (A)
            vec4(encodedNormal, 1.0f), // Encoded World Normal (XYZ)
            vec4(metallic, roughness, ao, 1.0f), // G-buffer packing: metallic, roughness, AO
            vec4(emissive, 1.0f), // Emissive (RGB)
            vec2u(v.ObjectId, v.InstanceId) // IDs
        );
    }
}
