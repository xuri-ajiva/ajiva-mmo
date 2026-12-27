using System.Numerics;
using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Per-vertex bone influences (up to 4 joints and normalized weights) for GPU skinning.</summary>
[GenerateWgsl]
public partial struct SkinVertex(
    uvec4 joints,
    vec4 weights
);

[GenerateWgsl]
public partial struct SkinVerticesBuffer(
    SkinVertex[] items
);

/// <summary>One 4x4 skinning matrix stored in the same row-major layout as <see cref="Matrix4x4"/>.</summary>
[GenerateWgsl]
public partial struct BoneMatrix(
    vec4 c0,
    vec4 c1,
    vec4 c2,
    vec4 c3
)
{
    public static BoneMatrix FromMatrix(Matrix4x4 m) => new(
        new vec4(m.M11, m.M12, m.M13, m.M14),
        new vec4(m.M21, m.M22, m.M23, m.M24),
        new vec4(m.M31, m.M32, m.M33, m.M34),
        new vec4(m.M41, m.M42, m.M43, m.M44));
}

[GenerateWgsl]
public partial struct BoneMatricesBuffer(
    BoneMatrix[] items
);

/// <summary>One skinned instance's input/output buffer slices for <see cref="SkinningShader"/>.</summary>
[GenerateWgsl]
public partial struct SkinJob(
    u32 sourceVertexOffset,
    u32 skinVertexOffset,
    u32 destVertexOffset,
    u32 boneOffset,
    u32 vertexCount,
    u32 pad0,
    u32 pad1,
    u32 pad2
);

[GenerateWgsl]
public partial struct SkinJobsBuffer(
    SkinJob[] items
);

/// <summary>Maps one compute workgroup of 64 vertices to its <see cref="SkinJob"/> and starting vertex.</summary>
[GenerateWgsl]
public partial struct SkinWorkgroup(
    u32 jobIndex,
    u32 firstVertex
);

[GenerateWgsl]
public partial struct SkinWorkgroupsBuffer(
    SkinWorkgroup[] items
);

[GenerateWgsl]
public partial struct SkinDispatchParams(
    u32 count,
    u32 pad0,
    u32 pad1,
    u32 pad2
);
