using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>
/// Parameters for the 3-tier world-snapped particle light clipmap (896 cells total: 8x6x8 near, 8x4x8 mid, 8x4x8 far).
/// </summary>
[GenerateWgsl]
public partial struct ParticleLightUniforms(
    // xyz = world-space min corner snapped to w, w = cell size in metres.
    vec4 tier0OriginAndSize,
    vec4 tier1OriginAndSize,
    vec4 tier2OriginAndSize,
    vec3 cameraPos,
    // Exponential smoothing factor in (0, 1]; 1 disables history blending.
    f32 smoothAlpha,
    u32 maxParticles,
    u32 maxLights,
    // Per-frame decay multiplier for unmatched previous-frame lights.
    f32 fadeFactor,
    u32 pad0
);

/// <summary>One non-empty world-space light cluster before top-K selection and temporal smoothing (48 bytes).</summary>
[GenerateWgsl]
public partial struct ParticleLightCandidate(
    vec3 position,
    f32 radius,
    vec3 color,
    f32 score,
    f32 cellSize,
    f32 pad0,
    f32 pad1,
    f32 pad2
);

[GenerateWgsl]
public partial struct ParticleLightCandidatesBuffer(
    ParticleLightCandidate[] items
);
