using System.Numerics;
using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

[GenerateShader]
public partial class PbrGBufferShader
{
    public partial struct SceneUniform(
        mat4 view,
        mat4 projection,
        vec3 cameraPosition,
        f32 time
    );

    public partial struct PbrMaterial(
        // Includes alpha
        vec4 baseColorFactor,
        f32 metallicFactor,
        f32 roughnessFactor,
        // How much the occlusion texture darkens: 0 = none, 1 = fully
        f32 occlusionStrength,
        u32 materialId,
        vec3 emissiveFactor,
        f32 normalScale,
        // Bits 0-4: which textures are bound (1 base color, 2 normal, 4 metallic-roughness, 8 emissive,
        // 16 occlusion). The same bit shifted left by 8 samples that texture with the second UV set.
        u32 textureFlags,
        f32 alphaCutoff,
        // 0=Opaque, 1=Mask, 2=Blend (drawn opaque until the transparent pass takes it)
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
    )
    {
        public void SetTransform(Matrix4x4 transform)
        {
            Transform0 = new vec4(transform.M11, transform.M12, transform.M13, transform.M14);
            Transform1 = new vec4(transform.M21, transform.M22, transform.M23, transform.M24);
            Transform2 = new vec4(transform.M31, transform.M32, transform.M33, transform.M34);
            Transform3 = new vec4(transform.M41, transform.M42, transform.M43, transform.M44);
        }

        public readonly Matrix4x4 GetTransform()
        {
            return new Matrix4x4(
                Transform0.x, Transform0.y, Transform0.z, Transform0.w,
                Transform1.x, Transform1.y, Transform1.z, Transform1.w,
                Transform2.x, Transform2.y, Transform2.z, Transform2.w,
                Transform3.x, Transform3.y, Transform3.z, Transform3.w
            );
        }
    }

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

    public partial struct MeshletVerticesBuffer(
        u32[] items
    );

    public partial struct VerticesBuffer(
        Vertex[] items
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
        vec4 highlightColor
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
    private MeshletVerticesBuffer meshletVertices;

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

    private static bool HasTexture(u32 flags, u32 textureBit)
    {
        return (flags & textureBit) != 0u;
    }

    private static vec2 UvFor(u32 flags, u32 textureBit, vec2 uv0, vec2 uv1)
    {
        if ((flags & (textureBit * 256u)) != 0u)
        {
            return uv1;
        }

        return uv0;
    }

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 index)
    {
        // See MeshletIndexShader for what an index holds.
        var meshlet = visibleMeshlets.Items[index >> 8];
        var i = instances.Items[meshlet.Instance];
        var a = vertices.Items[meshletVertices.Items[meshlet.FirstVertex + (index & 255u)]];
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
            i.HighlightColor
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

        // Sampled before any branch: WGSL allows derivatives only where control flow is uniform, which a material read
        // through a varying is not. Slots without a texture hold a small default.
        var baseColorTexel = textureSample(uBaseColorTexture, uSampler,
            UvFor(flags, TEX_BASECOLOR, v.TexCoord0, v.TexCoord1));
        var normalTexel = textureSample(uNormalTexture, uSampler,
            UvFor(flags, TEX_NORMAL, v.TexCoord0, v.TexCoord1));
        var metallicRoughnessTexel = textureSample(uMetallicRoughnessTexture, uSampler,
            UvFor(flags, TEX_METALLIC_ROUGHNESS, v.TexCoord0, v.TexCoord1));
        var emissiveTexel = textureSample(uEmissiveTexture, uSampler,
            UvFor(flags, TEX_EMISSIVE, v.TexCoord0, v.TexCoord1));
        var occlusionTexel = textureSample(uOcclusionTexture, uSampler,
            UvFor(flags, TEX_OCCLUSION, v.TexCoord0, v.TexCoord1));

        // --- Base Color & Alpha ---
        var baseColor = material.BaseColorFactor;
        if (HasTexture(flags, TEX_BASECOLOR))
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
        var finalWorldNormal = v.WorldNormal; // Start with interpolated geometric normal
        if (HasTexture(flags, TEX_NORMAL))
        {
            // Only X and Y are read (BC5 stores nothing else); Z is rebuilt from the unit length.
            var xy = normalTexel.xy * 2.0f - 1.0f;
            var z = sqrt(clamp(1.0f - dot(xy, xy), 0.0f, 1.0f));
            var tangentNormal = vec3(xy * material.NormalScale, z);

            // Construct TBN matrix (Tangent, Bitangent, Normal)
            var tbn = mat3x3f(normalize(v.WorldTangent), normalize(v.WorldBitangent), normalize(v.WorldNormal));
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
        var roughness = material.RoughnessFactor;
        var ao = 1.0f;

        if (HasTexture(flags, TEX_METALLIC_ROUGHNESS))
        {
            roughness = roughness * metallicRoughnessTexel.g;
            metallic = metallic * metallicRoughnessTexel.b;
        }

        if (HasTexture(flags, TEX_OCCLUSION))
        {
            ao = 1.0f + material.OcclusionStrength * (occlusionTexel.r - 1.0f);
        }

        // Clamp values to valid ranges
        roughness = clamp(roughness, 0.04f, 1.0f); // Avoid pure black roughness
        metallic = clamp(metallic, 0.0f, 1.0f);
        ao = clamp(ao, 0.0f, 1.0f);

        // --- Emissive ---
        var emissive = material.EmissiveFactor;
        if (HasTexture(flags, TEX_EMISSIVE))
        {
            emissive = emissive * emissiveTexel.rgb;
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
