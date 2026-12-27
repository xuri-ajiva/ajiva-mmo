using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>One view of the scene, for the meshlet culling and draw-argument shaders.</summary>
[GenerateWgsl]
public partial struct ViewUniforms(
    // World-space planes with unit normals; a point p is inside where dot(plane, (p, 1)) >= 0.
    vec4 plane0,
    vec4 plane1,
    vec4 plane2,
    vec4 plane3,
    vec4 plane4,
    vec4 plane5,
    // w 1: the eye's position. w 0: an orthographic view's direction.
    vec4 eye,
    u32 batchCount,
    u32 bucketCount,
    u32 chunkCapacity,
    u32 meshletCapacity,
    u32 triangleCapacity,
    // See LodScale.
    f32 lodScale,
    u32 padding1,
    u32 padding2
);

/// <summary>See <see cref="Engine.Common.Core.Assets.CookedMeshlet"/>, which must have the same layout.</summary>
[GenerateWgsl]
public partial struct Meshlet(
    vec3 center,
    f32 radius,
    vec3 coneAxis,
    f32 coneCutoff,
    u32 firstVertex,
    u32 firstTriangle,
    u32 triangleCount,
    u32 level,
    vec3 lodCenter,
    f32 lodRadius,
    vec3 parentCenter,
    f32 parentRadius,
    f32 error,
    f32 parentError,
    u32 padding0,
    u32 padding1
);

[GenerateWgsl]
public partial struct MeshletsBuffer(
    Meshlet[] items
);

/// <summary>See <see cref="Engine.Common.Core.Assets.CookedMeshletRun"/>, which must have the same layout.</summary>
[GenerateWgsl]
public partial struct MeshletRun(
    vec3 center,
    f32 radius,
    u32 firstMeshlet,
    u32 meshletCount,
    f32 minError,
    f32 maxParentError
);

[GenerateWgsl]
public partial struct MeshletRunsBuffer(
    MeshletRun[] items
);

[GenerateWgsl]
public partial struct Chunk(
    u32 instance,
    u32 firstMeshlet,
    u32 meshletCount,
    // The top bit marks double-sided materials.
    u32 bucket,
    // What the whole instance may be off by, in object space; negative if each meshlet decides for itself.
    f32 allowedError
);

[GenerateWgsl]
public partial struct ChunksBuffer(
    Chunk[] items
);

/// <summary>A meshlet in the frustum that last frame's depth hides, for <see cref="HiddenMeshletShader"/>.</summary>
[GenerateWgsl]
public partial struct HiddenMeshlet(
    u32 instance,
    u32 meshlet,
    // The top bit marks double-sided materials.
    u32 bucket
);

[GenerateWgsl]
public partial struct HiddenMeshletsBuffer(
    HiddenMeshlet[] items
);

/// <summary>The camera a depth pyramid was made with, see <see cref="DepthPyramidReduceShader"/>.</summary>
[GenerateWgsl]
public partial struct Occluders(
    mat4 view,
    // x_ndc = scale.x * x_view / -z_view, the same for y; depth_ndc = depthOffset + depthFactor / -z_view.
    vec2 projectionScale,
    f32 depthOffset,
    f32 depthFactor,
    // Of the finest level, in texels; 0 when there is no pyramid and nothing counts as hidden.
    vec2 pyramidSize,
    // Of a pixel, as a share of the screen.
    vec2 pixelSize
);

/// <summary>Storage buffer of atomic u32 counters or indirect dispatch arguments.</summary>
[GenerateWgsl]
public partial struct AtomicU32Buffer(
    atomic<u32>[] items
);

/// <summary>Storage buffer of u32 counts, indices, or indirect draw/dispatch arguments.</summary>
[GenerateWgsl]
public partial struct U32Buffer(
    u32[] items
);
