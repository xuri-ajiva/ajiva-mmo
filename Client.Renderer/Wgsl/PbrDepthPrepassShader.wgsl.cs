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
/// Groups 1 and 2 bind the scene buffers and material textures of <see cref="PbrGBufferShader"/>: the bindings used here
/// have the same numbers there (sampler 0, base color 1, normal 2). Group 0 binds <see cref="PbrForwardShader"/>'s scene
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

    public partial struct MeshletVerticesBuffer(
        u32[] items
    );

    public partial struct VerticesBuffer(
        Vertex[] items
    );

    public partial struct Varyings(
        [Builtin("position")] vec4 position,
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
        var clipPos = ubScene.Projection * ubScene.View * instanceTransform * vec4(a.PositionX, a.PositionY, a.PositionZ, 1.0f);

        // Upper 3x3 of the model matrix; right for rotation and uniform scale only.
        var normalMatrix = mat3x3f(vec4(instanceTransform[0]).xyz, vec4(instanceTransform[1]).xyz,
            vec4(instanceTransform[2]).xyz);
        var worldN = normalize(normalMatrix * vec3(a.NormalX, a.NormalY, a.NormalZ));
        var worldT = normalize(normalMatrix * vec3(a.TangentX, a.TangentY, a.TangentZ));
        var worldB = normalize(cross(worldN, worldT) * a.TangentW);
        return new Varyings(clipPos, vec2(a.Tex0CoordX, a.Tex0CoordY), vec2(a.Tex1CoordX, a.Tex1CoordY), worldN, worldT, worldB, i.MaterialIndex,
            materials.Items[i.MaterialIndex].ObjectId, i.IndexInDraw);
    }

    [FragmentShader]
    public PrepassTargets fs_main(Varyings v, [Builtin("front_facing")] bool frontFacing)
    {
        const u32 TEX_BASECOLOR = 1u;
        const u32 TEX_NORMAL = 2u;
        var material = materials.Items[v.MaterialIndex];
        var flags = material.TextureFlags;

        // Sampled before any branch: WGSL allows derivatives only where control flow is uniform, which a material read
        // through a varying is not. Slots without a texture hold a small default.
        var baseColorTexel = textureSample(uBaseColorTexture, uSampler,
            UvFor(flags, TEX_BASECOLOR, v.TexCoord0, v.TexCoord1));
        var normalTexel = textureSample(uNormalTexture, uSampler,
            UvFor(flags, TEX_NORMAL, v.TexCoord0, v.TexCoord1));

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

        var N = normalize(v.WorldNormal);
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

        return new PrepassTargets(vec4(N * 0.5f + 0.5f, 1.0f), vec2u(v.ObjectId, v.InstanceId));
    }
}
