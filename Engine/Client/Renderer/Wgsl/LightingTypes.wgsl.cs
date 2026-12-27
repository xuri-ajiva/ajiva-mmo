using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>A directional or point light, with optional point-light shadow cube metadata.</summary>
[GenerateWgsl]
public partial struct LightData(
    vec3 position,
    // 0 = directional (position holds the direction), 1 = point
    u32 type,
    vec3 color,
    f32 radius,
    // Where the light was when its shadow map was drawn, and how far the map reaches.
    vec3 shadowOrigin,
    f32 shadowReach,
    // 1 to 3 for the cube arrays of LightShadowPipeline, 0 for none.
    u32 shadowMap,
    u32 shadowIndex,
    f32 shadowStrength,
    // How wide a texel of the map is at 1 metre.
    f32 shadowTexel,
    // See ShaderCommon.ConeShare; zero for a light that shines in every direction.
    vec4 cone,
    // Half as wide as what glows, in metres: the bigger, the softer its highlights.
    f32 size,
    // How much of its highlights is left out, from 0 to 1.
    f32 dullness,
    // How wide the soft edge of its shadows is to either side, in metres; 0 for as narrow as the map allows, and cheap.
    f32 shadowBlur,
    u32 padding0
);

[GenerateWgsl]
public partial struct LightsBuffer(
    LightData[] lights
);

/// <summary>Written by <see cref="ClusterLightCullingShader"/>: per cluster a group bitmask, then light bitmasks.</summary>
[GenerateWgsl]
public partial struct ClusterLights(
    u32[] entries
);

/// <summary>
/// The sun's cascades from <see cref="Engine.Client.Renderer.Shadows.ShadowCascades"/>; the shadow applies only to the
/// light at <c>lightIndex</c>. Biases are in texels of the cascade a receiver falls in.
/// </summary>
[GenerateWgsl]
public partial struct ShadowUniforms(
    mat4 cascade0,
    mat4 cascade1,
    mat4 cascade2,
    mat4 cascade3,
    vec4 splitFar,
    vec4 texelWorldSize,
    // Metres from each map's near plane to its far one.
    vec4 depthRange,
    u32 enabled,
    u32 lightIndex,
    u32 cascadeCount,
    u32 filterRadius,
    f32 depthBias,
    f32 normalOffset,
    f32 blendFraction,
    f32 inverseMapSize,
    // Of half the angle the sun spans; 0 gives every edge the same filter radius.
    f32 sunTangent,
    // Bit n is set when cascade n has glass in uGlassMap.
    u32 glassCascades,
    u32 padding0,
    u32 padding1
);

/// <summary>The sky's light on matt surfaces; see <see cref="SkyIrradianceShader"/>, which writes it.</summary>
[GenerateWgsl]
public partial struct SkyDiffuseUniforms(
    vec4 c0,
    vec4 c1,
    vec4 c2,
    vec4 c3,
    vec4 c4,
    vec4 c5,
    vec4 c6,
    vec4 c7,
    vec4 c8
);

/// <summary>The first coefficient of <see cref="SkyDiffuseUniforms"/>: the sky's average radiance.</summary>
[GenerateWgsl]
public partial struct SkyAverage(
    vec4 light
);

/// <summary>Current and target auto-exposure state shared across histogram, exposure, and merge passes.</summary>
[GenerateWgsl]
public partial struct ExposureState(
    f32 exposure,
    // The average of the picture without exposure.
    f32 luminance,
    f32 target,
    f32 padding
);
