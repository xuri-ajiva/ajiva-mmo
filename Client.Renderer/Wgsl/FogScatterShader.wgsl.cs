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
        f32 skyStrength,
        f32 startDistance,
        f32 fadeDistance,
        f32 padding0,
        f32 padding1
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

    /// <summary>Previous frame's camera and per-frame jitter for temporal reprojection of the fog grid.</summary>
    public partial struct TemporalUniforms(
        mat4 prevViewProjection,
        // Per-frame quasi-random offset in [0, 1)^3; (0.5, 0.5, 0.5) when history is off.
        vec3 jitter,
        // 0 when no valid history is available.
        f32 historyWeight,
        f32 prevDistance,
        f32 padding0,
        f32 padding1,
        f32 padding2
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

    [Group(0), BindingMode(BindingType.Uniform)]
    private TemporalUniforms ubTemporal;

    [Group(0)] private readonly texture_3d<f32> uHistory = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uHistorySampler = null!;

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

    /// <summary>The start ramp at ray distance <paramref name="t"/> from the camera: 0 before start, 1 past fade.</summary>
    private f32 StartRamp(f32 t)
    {
        if (ub.FadeDistance <= 0.0f)
        {
            return step(ub.StartDistance, t);
        }

        return clamp((t - ub.StartDistance) / ub.FadeDistance, 0.0f, 1.0f);
    }

    /// <summary>Exact average of <see cref="StartRamp"/> over a ray interval, so cells crossing the start don't pop.</summary>
    private f32 AverageStartRamp(f32 a, f32 b)
    {
        if (b <= ub.StartDistance)
        {
            return 0.0f;
        }

        var end = ub.StartDistance + ub.FadeDistance;
        if (a >= end)
        {
            return 1.0f;
        }

        var full = max(b - max(a, end), 0.0f);
        var ramp = 0.0f;
        if (ub.FadeDistance > 0.0f)
        {
            var r0 = clamp(a, ub.StartDistance, end);
            var r1 = clamp(b, ub.StartDistance, end);
            ramp = ((r0 + r1) * 0.5f - ub.StartDistance) / ub.FadeDistance * (r1 - r0);
        }

        return (ramp + full) / max(b - a, 1e-6f);
    }

    [ComputeShader]
    [WorkgroupSize(4, 4, 4)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        const f32 sunSamples = 8.0f;
        // Minimum point-light core radius in metres; grows with XY froxel width at distance to prevent sparkles.
        const f32 minBulbRadius = 0.15f;
        var counts = textureDimensions(uCells);
        if (id.x < counts.x && id.y < counts.y && id.z < counts.z)
        {
            var size = vec3(f32(counts.x), f32(counts.y), f32(counts.z));
            var cell = vec3(f32(id.x), f32(id.y), f32(id.z));
            // Unjittered cell centre for temporal reprojection, so a stationary camera hits the same texel exactly.
            var baseUv = (cell.xy + 0.5f) / size.xy;
            var baseRay = ub.Forward + ub.Right * (baseUv.x * 2.0f - 1.0f) + ub.Up * (1.0f - baseUv.y * 2.0f);
            var centerPos = ub.CameraPosition + baseRay * DepthAt((cell.z + 0.5f) / size.z);

            var uv = (cell.xy + ubTemporal.Jitter.xy) / size.xy;
            var ray = ub.Forward + ub.Right * (uv.x * 2.0f - 1.0f) + ub.Up * (1.0f - uv.y * 2.0f);
            var stretch = length(ray);
            var direction = ray / stretch;
            var xyCellPerMetre = max(length(ub.Right) / size.x, length(ub.Up) / size.y) * 2.0f / stretch;
            var cellStart = DepthAt(cell.z / size.z);
            var cellEnd = DepthAt((cell.z + 1.0f) / size.z);
            var tStart = cellStart * stretch;
            var tEnd = cellEnd * stretch;
            if (tEnd <= ub.StartDistance)
            {
                textureStore(uCells, id, vec4(0.0f));
            }
            else
            {
                var cellLength = max(tEnd - tStart, 1e-6f);
                var activeStart = max(tStart, ub.StartDistance);
                var activeCellStart = activeStart / stretch;
                var activeMid = (activeStart + tEnd) * 0.5f;
                var position = ub.CameraPosition + direction * activeMid;
                var cellDensity = ub.Density * exp(min((ub.Height - position.y) * ub.InverseFalloff, 4.0f)) *
                                  AverageStartRamp(tStart, tEnd);

                var skySunLight = (ubSky.Light.rgb + ub.Ambient) * ub.SkyStrength;
                var lampScatter = vec3(0.0f);
                // A bit per light, and before them a bit per word that has any; see ClusterLightCullingShader.
                // Union the start and end clusters so lights near a cluster Z-boundary are never missed.
                var wordCount = (ubScene.LightCount + 31u) / 32u;
                var groupCount = (wordCount + 31u) / 32u;
                var stride = groupCount + wordCount;
                var startA = ClusterOf(uv, activeCellStart) * stride;
                var startB = ClusterOf(uv, cellEnd) * stride;
                for (var group = 0u; group < groupCount; group++)
                {
                    var groupWords = clusterLights.Entries[startA + group] | clusterLights.Entries[startB + group];
                    for (var words = groupWords; words != 0u; words = words & (words - 1u))
                    {
                        var word = group * 32u + firstTrailingBit(words);
                        var wordBits = clusterLights.Entries[startA + groupCount + word] |
                                       clusterLights.Entries[startB + groupCount + word];
                        for (var bits = wordBits; bits != 0u; bits = bits & (bits - 1u))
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
                                    for (var i = 0.0f; i < sunSamples; i += 1.0f)
                                    {
                                        // Spreads evenly however many there are (Roberts, "The Unreasonable Effectiveness
                                        // of Quasirandom Sequences").
                                        var at = (cell.xy + fract(ubTemporal.Jitter.xy +
                                                                  vec2(0.7548776662f, 0.5698402910f) * (i + 0.5f))) / size.xy;
                                        var depth = mix(activeCellStart, cellEnd, (i + ubTemporal.Jitter.z) / sunSamples);
                                        reached += SunAt(ub.CameraPosition + (ub.Forward + ub.Right * (at.x * 2.0f - 1.0f) +
                                                                              ub.Up * (1.0f - at.y * 2.0f)) * depth, depth);
                                    }

                                    reached = reached / sunSamples;
                                }

                                skySunLight += lamp.Color * reached *
                                               (Phase(dot(direction, -normalize(lamp.Position))) * ub.SunStrength);
                                continue;
                            }

                            // Equi-angular integration along [segStart, segEnd] (Kulla and Fajardo, 2012): removes the
                            // 1/r^2 singularity and integrates Phase smoothly across the lamp, so moving along Z does
                            // not flicker across slice boundaries.
                            var fromCamera = lamp.Position - ub.CameraPosition;
                            var closestT = dot(fromCamera, direction);
                            var perpSqr = max(dot(fromCamera, fromCamera) - closestT * closestT, 0.0f);
                            var radiusSqr = lamp.Radius * lamp.Radius;
                            if (perpSqr >= radiusSqr)
                            {
                                continue;
                            }

                            var halfChord = sqrt(radiusSqr - perpSqr);
                            var segStart = max(activeStart, closestT - halfChord);
                            var segEnd = min(tEnd, closestT + halfChord);
                            if (segStart >= segEnd)
                            {
                                continue;
                            }

                            var bulbRadius = max(minBulbRadius, max(closestT, 0.0f) * xyCellPerMetre);
                            var h = sqrt(perpSqr + bulbRadius * bulbRadius);
                            var angleStart = atan((segStart - closestT) / h);
                            var angleEnd = atan((segEnd - closestT) / h);
                            var angleSpan = angleEnd - angleStart;
                            var sampleCount = clamp(ceil(angleSpan * 4.0f), 1.0f, 8.0f);
                            var dAngle = angleSpan / sampleCount;
                            var lampSum = 0.0f;
                            for (var s = 0.0f; s < sampleCount; s += 1.0f)
                            {
                                var angle = angleStart + dAngle * (s + ubTemporal.Jitter.z);
                                var along = h * tan(angle);
                                var t = closestT + along;
                                var samplePos = ub.CameraPosition + direction * t;
                                var distSqr = perpSqr + along * along;
                                var falloff = pow(max(0.0f, 1.0f - pow(sqrt(distSqr) / lamp.Radius, 4.0f)), 2.0f);
                                var phase = Phase(-sin(angle));
                                var weight = StartRamp(t) * exp(min((ub.Height - samplePos.y) * ub.InverseFalloff, 4.0f));
                                lampSum += falloff * phase * LampAt(lamp, samplePos) * weight;
                            }

                            var avgInScatter = (lampSum * dAngle / h) / cellLength;
                            lampScatter += lamp.Color * (avgInScatter * ub.LampStrength * ub.Density);
                        }
                    }
                }

                var current = vec4((skySunLight * cellDensity + lampScatter) * ub.Color, cellDensity);
                if (ubTemporal.HistoryWeight > 0.0f && ubTemporal.PrevDistance > 0.0f)
                {
                    var prevClip = ubTemporal.PrevViewProjection * vec4(centerPos, 1.0f);
                    var prevDepth = prevClip.w;
                    if (prevDepth > 0.0f && prevDepth < ubTemporal.PrevDistance)
                    {
                        var prevUv = prevClip.xy / prevDepth * vec2(0.5f, -0.5f) + 0.5f;
                        var prevShare = log2(prevDepth / ubTemporal.PrevDistance * 31.0f + 1.0f) / 5.0f;
                        if (prevUv.x >= 0.0f && prevUv.x <= 1.0f && prevUv.y >= 0.0f && prevUv.y <= 1.0f &&
                            prevShare >= 0.0f && prevShare <= 1.0f)
                        {
                            var history = textureSampleLevel(uHistory, uHistorySampler, vec3(prevUv, prevShare), 0.0f);
                            current = mix(current, history, ubTemporal.HistoryWeight);
                        }
                    }
                }

                textureStore(uCells, id, current);
            }
        }
    }
}
