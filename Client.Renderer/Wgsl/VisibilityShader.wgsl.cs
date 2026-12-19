using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Draws opaque meshlets into the visibility buffer, multisampled: only which triangle covers each sample, and its
/// depth. <see cref="PbrMaterialShader"/> works out everything else once per pixel and surface, for what stays visible.
/// </summary>
/// <remarks>
/// A sample's id is the drawn index of its triangle's first corner plus one (0 is no triangle), split over two 16-bit
/// channels because WebGPU doesn't multisample one 32-bit integer. The index names the meshlet in its upper 24 bits,
/// and the triangle in the lower 8, see <see cref="Client.Renderer.Resources.MeshletMesh"/>.
/// Groups 1 and 2 bind the scene buffers and material textures of <see cref="PbrGBufferShader"/>, with the same
/// numbers; group 0 binds <see cref="PbrForwardShader"/>'s scene uniforms.
/// </remarks>
[GenerateShader]
public partial class VisibilityShader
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

    public partial struct MeshletDataBuffer(
        u32[] items
    );

    public partial struct VerticesBuffer(
        Vertex[] items
    );

    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        u32 index,
        u32 materialIndex,
        vec2 texCoord
    );

    public partial struct VisibilityTarget(
        uvec2 id,
        [Builtin("sample_mask")] u32 coverage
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

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 index)
    {
        // See MeshletIndexShader for what an index holds.
        var meshlet = visibleMeshlets.Items[index >> 8];
        var i = instances.Items[meshlet.Instance];
        var a = vertices.Items[meshletData.Items[meshlet.FirstVertex + (index & 255u)]];
        var transform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
        var clipPos = ubScene.Projection * ubScene.View * transform * vec4(a.PositionX, a.PositionY, a.PositionZ, 1.0f);
        var texCoord = vec2(a.Tex0CoordX, a.Tex0CoordY);
        // The flag for the second UV set of the base color texture.
        if ((materials.Items[i.MaterialIndex].TextureFlags & 256u) != 0u)
        {
            texCoord = vec2(a.Tex1CoordX, a.Tex1CoordY);
        }

        return new Varyings(clipPos, index, i.MaterialIndex, texCoord);
    }

    [FragmentShader]
    public VisibilityTarget fs_main(Varyings v)
    {
        const u32 TEX_BASECOLOR = 1u;
        const u32 sampleCount = 4u; // VisibilityPipeline.SampleCount
        var material = materials.Items[v.MaterialIndex];
        var alpha = material.BaseColorFactor.a;
        var texel = textureSample(uBaseColorTexture, uSampler, v.TexCoord);
        if ((material.TextureFlags & TEX_BASECOLOR) != 0u)
        {
            alpha = alpha * texel.a;
        }

        var alphaWidth = fwidth(alpha);

        // Alpha to coverage: sharpen alpha to about one pixel around the cutoff (Golus, "Anti-aliased Alpha Test"), then
        // cover that share of the samples. The mask of the first n samples is 2^n - 1.
        var coverage = u32(exp2(f32(sampleCount))) - 1u;
        if (material.AlphaMode == 1u /* Mask */)
        {
            var sharpened = (alpha - material.AlphaCutoff) / max(alphaWidth, 1e-4f) + 0.5f;
            var covered = round(clamp(sharpened, 0.0f, 1.0f) * f32(sampleCount));
            coverage = u32(exp2(covered)) - 1u;
            if (covered == 0.0f)
            {
                discard();
            }
        }

        var id = v.Index + 1u;
        return new VisibilityTarget(vec2u(id >> 16, id & 65535u), coverage);
    }
}
