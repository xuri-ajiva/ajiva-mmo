using System.Numerics;
using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>PBR material factors and texture flags uploaded to the scene materials buffer.</summary>
[GenerateWgsl]
public partial struct PbrMaterial(
    vec4 baseColorFactor,
    f32 metallicFactor,
    f32 roughnessFactor,
    f32 occlusionStrength,
    u32 materialId,
    vec3 emissiveFactor,
    f32 normalScale,
    // Bit per bound texture (1 baseColor, 2 normal, 4 metallicRoughness, 8 emissive,
    // 16 occlusion). The same bit shifted left by 8 samples that texture with the second UV set.
    u32 textureFlags,
    f32 alphaCutoff,
    // 0=Opaque, 1=Mask, 2=Blend
    u32 alphaMode,
    u32 objectId,
    // Engine.Common.Core.Assets.SurfacePattern, and its units per metre.
    u32 pattern,
    f32 patternScale,
    f32 wetness,
    f32 retroreflection,
    // Not 0 if any of the following is, which are Engine.Common.Core.Assets.MaterialData's; see SurfaceLayers.
    u32 layers,
    f32 clearcoat,
    f32 clearcoatRoughness,
    f32 iridescence,
    vec3 sheen,
    f32 sheenRoughness,
    vec3 subsurface,
    f32 strands,
    vec3 underColor,
    f32 knit,
    // In nanometres.
    f32 filmThickness,
    f32 filmVariation,
    u32 padding0,
    u32 padding1
);

[GenerateWgsl]
public partial struct MaterialsBuffer(
    PbrMaterial[] items
);

/// <summary>Per-instance transform, highlight, and material index in the scene instances buffer.</summary>
[GenerateWgsl]
public partial struct SceneInstance(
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

[GenerateWgsl]
public partial struct InstancesBuffer(
    SceneInstance[] items
);

/// <summary>A meshlet in view. Its place in the list is the upper 24 bits of the indices that draw it.</summary>
[GenerateWgsl]
public partial struct VisibleMeshlet(
    u32 instance,
    u32 firstVertex,
    u32 firstTriangle,
    u32 triangleCount,
    u32 bucket,
    // Where its triangles start among its bucket's.
    u32 triangleInBucket,
    u32 level
);

[GenerateWgsl]
public partial struct VisibleMeshletsBuffer(
    VisibleMeshlet[] items
);

/// <summary>See <see cref="Engine.Client.Renderer.Resources.SceneBuffers.MeshletData"/>.</summary>
[GenerateWgsl]
public partial struct MeshletDataBuffer(
    u32[] items
);
