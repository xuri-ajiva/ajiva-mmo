using Generators;
using GlmSharp;

namespace Client.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Per-view camera, ambient, and light-cluster settings shared by scene shading and fog passes.</summary>
[GenerateWgsl]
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
    // Client.Renderer.SurfaceView
    u32 surfaceView
);
