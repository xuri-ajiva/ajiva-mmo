using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Uniform parameters shared by all fog scatter, integration, and sampling passes.</summary>
[GenerateWgsl]
public partial struct FogUniforms(
    vec3 cameraPosition,
    f32 density,
    // The view direction at the middle of the screen, and what going to its right and top edge adds to it. Times a
    // view depth they lead to the point there.
    vec3 forward,
    // 0 while there is no fog.
    f32 distance,
    vec3 right,
    f32 height,
    vec3 up,
    f32 inverseFalloff,
    vec3 color,
    f32 anisotropy,
    vec3 toSun,
    f32 sunStrength,
    vec3 sunColor,
    f32 lampStrength,
    // On top of the sky's.
    vec3 ambient,
    f32 skyStrength,
    f32 startDistance,
    f32 fadeDistance,
    f32 beamSaturation,
    // From 0 for even fog to 1 for banks with clear air between them.
    f32 patchiness,
    // How far the wind has carried the banks, in multiples of their size, from 0 to 256.
    vec3 patchDrift,
    // One over the size of the largest banks, per metre.
    f32 patchFrequency
);
