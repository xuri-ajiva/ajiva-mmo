using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Lights the fog: for every cell of a grid in front of the camera, how much light the fog in it sends to the camera per
/// metre (rgb) and how much it takes from what passes through (alpha). Sun, lamps and sky count, with the shadows
/// surfaces get (Wronski, "Volumetric Fog", 2014). <see cref="FogIntegrateShader"/> adds the cells up.
/// </summary>
/// <remarks>
/// Cells cover the screen evenly; their depth grows exponentially from the camera to the fog's distance, see
/// <see cref="DepthAt"/>, which <see cref="SceneMergeShader"/> and <see cref="PbrForwardShader"/> invert.
/// </remarks>
[GenerateShader]
public partial class FogScatterShader
{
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
        f32 skyStrength
    );

    /// <summary>The layout of <see cref="PbrForwardShader.SceneUniform"/>.</summary>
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

    /// <summary>The layout of <see cref="PbrDeferredLightingShader.LightData"/>, whose buffer is bound here.</summary>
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
        f32 shadowTexel
    );

    public partial struct LightsBuffer(
        LightData[] lights
    );

    /// <summary>See <see cref="ClusterLightCullingShader"/>.</summary>
    public partial struct ClusterLights(
        u32[] entries
    );

    /// <summary>The layout of <see cref="PbrForwardShader.ShadowUniforms"/>.</summary>
    public partial struct ShadowUniforms(
        mat4 cascade0,
        mat4 cascade1,
        mat4 cascade2,
        mat4 cascade3,
        vec4 splitFar,
        vec4 texelWorldSize,
        vec4 depthRange,
        u32 enabled,
        u32 lightIndex,
        u32 cascadeCount,
        u32 filterRadius,
        f32 depthBias,
        f32 normalOffset,
        f32 blendFraction,
        f32 inverseMapSize,
        f32 sunTangent,
        u32 glassCascades,
        u32 padding0,
        u32 padding1
    );

    /// <summary>The first of <see cref="PbrForwardShader.SkyDiffuseUniforms"/>: the sky's average.</summary>
    public partial struct SkyAverage(
        vec4 light
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private FogUniforms ub;

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer lightsBuffer;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ClusterLights clusterLights;

    [Group(0), BindingMode(BindingType.Uniform)]
    private ShadowUniforms ubShadow;

    [Group(0)] private readonly texture_depth_2d_array uShadowMap = null!;

    [Group(0), BindingMode(BindingType.Comparison)]
    private readonly sampler_comparison uShadowSampler = null!;

    [Group(0)] private readonly texture_2d_array<f32> uGlassMap = null!;
    [Group(0)] private readonly sampler uGlassSampler = null!;

    [Group(0), BindingMode(BindingType.Uniform)]
    private SkyAverage ubSky;

    [Group(0)] private readonly texture_depth_cube_array uLightShadows1 = null!;
    [Group(0)] private readonly texture_depth_cube_array uLightShadows2 = null!;
    [Group(0)] private readonly texture_depth_cube_array uLightShadows3 = null!;

    [Group(0), BindingMode(BindingType.Comparison)]
    private readonly sampler_comparison uLightShadowSampler = null!;

    [Group(0)] private readonly texture_storage_3d<rgba16float, write> uCells = null!;

    /// <summary>The view depth a share of the way through the grid, from 0 to 1.</summary>
    private f32 DepthAt(f32 share)
    {
        const f32 growth = 5.0f; // The last cells are about 2^5 times as deep as the first.
        return ub.Distance * (exp2(growth * share) - 1.0f) / (exp2(growth) - 1.0f);
    }

    /// <summary>The share of light that goes on at an angle (Henyey and Greenstein), per steradian.</summary>
    private f32 Phase(f32 cosine)
    {
        var g = ub.Anisotropy;
        return (1.0f - g * g) / (12.56637061436f * pow(1.0f + g * g - 2.0f * g * cosine, 1.5f));
    }

    private mat4 CascadeMatrix(u32 cascade)
    {
        if (cascade == 0u)
        {
            return ubShadow.Cascade0;
        }

        if (cascade == 1u)
        {
            return ubShadow.Cascade1;
        }

        if (cascade == 2u)
        {
            return ubShadow.Cascade2;
        }

        return ubShadow.Cascade3;
    }

    /// <summary>What of the sun reaches a point, tinted by glass; everything past the last cascade.</summary>
    private vec3 SunAt(vec3 position, f32 viewDepth)
    {
        var count = ubShadow.CascadeCount;
        if (ubShadow.Enabled == 0u || viewDepth >= ubShadow.SplitFar.w)
        {
            return vec3(1.0f);
        }

        // Unused cascades repeat the last one's end.
        var cascade = min(u32(step(ubShadow.SplitFar.x, viewDepth) + step(ubShadow.SplitFar.y, viewDepth) +
                              step(ubShadow.SplitFar.z, viewDepth)), count - 1u);
        // Orthographic, so w is 1.
        var clip = CascadeMatrix(cascade) * vec4(position, 1.0f);
        var uv = clip.xy * vec2(0.5f, -0.5f) + 0.5f;
        var depth = min(clip.z, 1.0f);
        var light = vec3(textureSampleCompareLevel(uShadowMap, uShadowSampler, uv, cascade, depth));
        if ((ubShadow.GlassCascades & (1u << (i32)cascade)) != 0u)
        {
            // Alpha is how far the glass nearest to the sun is above the map's far end.
            var glass = textureSampleLevel(uGlassMap, uGlassSampler, uv, cascade, 0.0f);
            if (glass.a > 1.0f - depth)
            {
                light = light * glass.rgb;
            }
        }

        return light;
    }

    /// <summary>What of a lamp reaches a point.</summary>
    private f32 LampAt(LightData light, vec3 position)
    {
        const f32 near = 0.05f; // LightShadowPipeline.Near
        if (light.ShadowMap == 0u)
        {
            return 1.0f;
        }

        var fromLight = position - light.ShadowOrigin;
        // A cube face measures depth along its axis.
        var distance = max(abs(fromLight.x), max(abs(fromLight.y), abs(fromLight.z)));
        var depth = max(near * (light.ShadowReach / max(distance, near) - 1.0f) / (light.ShadowReach - near), 0.0f);
        var lit = 0.0f;
        if (light.ShadowMap == 1u)
        {
            lit = textureSampleCompareLevel(uLightShadows1, uLightShadowSampler, fromLight, light.ShadowIndex, depth);
        }
        else if (light.ShadowMap == 2u)
        {
            lit = textureSampleCompareLevel(uLightShadows2, uLightShadowSampler, fromLight, light.ShadowIndex, depth);
        }
        else
        {
            lit = textureSampleCompareLevel(uLightShadows3, uLightShadowSampler, fromLight, light.ShadowIndex, depth);
        }

        return mix(1.0f, lit, light.ShadowStrength);
    }

    private u32 ClusterOf(vec2 uv, f32 viewDepth)
    {
        var counts = ubScene.ClusterCounts;
        // Cluster tiles count from the bottom.
        var tile = vec2u(vec2(uv.x, 1.0f - uv.y) * vec2(f32(counts.x), f32(counts.y)));
        var slices = f32(counts.z);
        var slice = u32(clamp(floor(log2(max(viewDepth, 1e-4f) / ubScene.SliceNear) /
                                    log2(ubScene.SliceFar / ubScene.SliceNear) * slices), 0.0f, slices - 1.0f));
        return (slice * counts.y + tile.y) * counts.x + tile.x;
    }

    [ComputeShader]
    [WorkgroupSize(4, 4, 4)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        const f32 sunSamples = 8.0f;
        var counts = textureDimensions(uCells);
        if (id.x < counts.x && id.y < counts.y && id.z < counts.z)
        {
            var size = vec3(f32(counts.x), f32(counts.y), f32(counts.z));
            var cell = vec3(f32(id.x), f32(id.y), f32(id.z));
            var uv = (cell.xy + 0.5f) / size.xy;
            var ray = ub.Forward + ub.Right * (uv.x * 2.0f - 1.0f) + ub.Up * (1.0f - uv.y * 2.0f);
            var cellStart = DepthAt(cell.z / size.z);
            var cellEnd = DepthAt((cell.z + 1.0f) / size.z);
            var viewDepth = (cellStart + cellEnd) * 0.5f;
            var position = ub.CameraPosition + ray * viewDepth;
            var direction = normalize(ray);
            var density = ub.Density * exp(min((ub.Height - position.y) * ub.InverseFalloff, 4.0f));

            var light = (ubSky.Light.rgb + ub.Ambient) * ub.SkyStrength;
            // A bit per light, and before them a bit per word that has any; see ClusterLightCullingShader.
            var wordCount = (ubScene.LightCount + 31u) / 32u;
            var groupCount = (wordCount + 31u) / 32u;
            var start = ClusterOf(uv, viewDepth) * (groupCount + wordCount);
            for (var group = 0u; group < groupCount; group++)
            {
                for (var words = clusterLights.Entries[start + group]; words != 0u; words = words & (words - 1u))
                {
                    var word = group * 32u + firstTrailingBit(words);
                    for (var bits = clusterLights.Entries[start + groupCount + word]; bits != 0u; bits = bits & (bits - 1u))
                    {
                        var lightIndex = word * 32u + firstTrailingBit(bits);
                        var lamp = lightsBuffer.Lights[lightIndex];
                        if (lamp.Type == 0u)
                        {
                            var reached = vec3(1.0f);
                            if (lightIndex == ubShadow.LightIndex)
                            {
                                // Spread over the cell, whose far ones are metres deep.
                                reached = vec3(0.0f);
                                for (var i = 0.5f; i < sunSamples; i += 1.0f)
                                {
                                    // Spreads evenly however many there are (Roberts, "The Unreasonable Effectiveness
                                    // of Quasirandom Sequences").
                                    var at = (cell.xy + fract(vec2(0.7548776662f, 0.5698402910f) * i)) / size.xy;
                                    var depth = mix(cellStart, cellEnd, i / sunSamples);
                                    reached += SunAt(ub.CameraPosition + (ub.Forward + ub.Right * (at.x * 2.0f - 1.0f) +
                                                                          ub.Up * (1.0f - at.y * 2.0f)) * depth, depth);
                                }

                                reached = reached / sunSamples;
                            }

                            light += lamp.Color * reached *
                                     (Phase(dot(direction, -normalize(lamp.Position))) * ub.SunStrength);
                            continue;
                        }

                        var toLight = lamp.Position - position;
                        var distanceSqr = dot(toLight, toLight);
                        if (distanceSqr > lamp.Radius * lamp.Radius)
                        {
                            continue;
                        }

                        // As for surfaces, but within half a cell the distance is the cell's, not its middle's.
                        var falloff = pow(max(0.0f, 1.0f - pow(sqrt(distanceSqr) / lamp.Radius, 4.0f)), 2.0f);
                        var radiance = falloff / max(distanceSqr, max((cellEnd - cellStart) * (cellEnd - cellStart) * 0.25f, 1e-2f));
                        light += lamp.Color * (radiance * LampAt(lamp, position) * ub.LampStrength *
                                               Phase(dot(direction, toLight) / max(sqrt(distanceSqr), 1e-3f)));
                    }
                }
            }

            textureStore(uCells, id, vec4(light * ub.Color * density, density));
        }
    }
}
