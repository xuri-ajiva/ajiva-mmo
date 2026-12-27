using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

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
[WgslImport(typeof(SceneUniform))]
[WgslImport(typeof(LightData))]
[WgslImport(typeof(LightsBuffer))]
[WgslImport(typeof(ClusterLights))]
[WgslImport(typeof(ShadowUniforms))]
[WgslImport(typeof(SkyAverage))]
[WgslImport(typeof(FogUniforms))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(ShadowCommon))]
[WgslImport(typeof(FogCommon))]
public partial class FogScatterShader
{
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
        var clip = ShadowCommon.CascadeMatrix(ubShadow, cascade) * vec4(position, 1.0f);
        var uv = clip.xy * vec2(0.5f, -0.5f) + 0.5f;
        var depth = min(clip.z, 1.0f);
        var light = vec3(textureSampleCompareLevel(uShadowMap, uShadowSampler, uv, cascade, depth));
        if ((ubShadow.GlassCascades & (1u << (i32)cascade)) != 0u)
        {
            // Alpha is how far the glass nearest to the sun is above the map's far end.
            var glass = textureSampleLevel(uGlassMap, uGlassSampler, uv, cascade, 0.0f);
            if (glass.a > 1.0f - depth)
            {
                var luma = dot(glass.rgb, vec3(0.2126f, 0.7152f, 0.0722f));
                var tint = max(mix(vec3(luma), glass.rgb, ub.BeamSaturation), vec3(0.0f));
                light = light * tint;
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

    /// <summary>A number from 0 to 1 for each corner of a grid that repeats every 64 cells.</summary>
    private static f32 PatchCorner(vec3 corner)
    {
        // Hoskins, "Hash without Sine".
        var p = fract((corner - floor(corner / 64.0f) * 64.0f + 0.5f) * 0.1031f);
        var mixed = p + dot(p, vec3(p.z, p.y, p.x) + 31.32f);
        return fract((mixed.x + mixed.y) * mixed.z);
    }

    /// <summary>Smooth noise from 0 to 1.</summary>
    private static f32 PatchNoise(vec3 position)
    {
        var corner = floor(position);
        var t = position - corner;
        var s = t * t * (3.0f - 2.0f * t);
        var bottom = mix(
            mix(PatchCorner(corner), PatchCorner(corner + vec3(1.0f, 0.0f, 0.0f)), s.x),
            mix(PatchCorner(corner + vec3(0.0f, 0.0f, 1.0f)), PatchCorner(corner + vec3(1.0f, 0.0f, 1.0f)), s.x), s.z);
        var top = mix(
            mix(PatchCorner(corner + vec3(0.0f, 1.0f, 0.0f)), PatchCorner(corner + vec3(1.0f, 1.0f, 0.0f)), s.x),
            mix(PatchCorner(corner + vec3(0.0f, 1.0f, 1.0f)), PatchCorner(corner + vec3(1.0f, 1.0f, 1.0f)), s.x), s.z);
        return mix(bottom, top, s.y);
    }

    /// <summary>
    /// How dense the fog is at a point compared to its average: banks, frayed into wisps, that the wind carries along.
    /// </summary>
    /// <param name="cellSize">In metres; finer wisps than the grid can hold are left out.</param>
    private f32 PatchAt(vec3 position, f32 cellSize)
    {
        if (ub.Patchiness <= 0.0f)
        {
            return 1.0f;
        }

        var place = position * ub.PatchFrequency;
        // Bends the banks, so they trail off instead of being round.
        var bend = PatchNoise((place - ub.PatchDrift) * 2.0f + 17.0f) - 0.5f;
        place = place + vec3(bend, bend * -0.6f, bend * 0.8f) * 0.7f;
        var sum = 0.0f;
        var weights = 0.0f;
        var weight = 1.0f;
        var frequency = 1.0f;
        for (var i = 0.0f; i < 5.0f; i += 1.0f)
        {
            // Small wisps are faster than the bank they are part of, so it changes on its way. In quarters, so that the
            // noise repeats when the drift starts over.
            var noise = PatchNoise((place - ub.PatchDrift * (1.0f + 0.25f * i)) * frequency);
            var resolved = clamp(1.5f - cellSize * ub.PatchFrequency * frequency, 0.0f, 1.0f);
            sum += mix(0.5f, noise, resolved) * weight;
            weights += weight;
            weight = weight * 0.55f;
            frequency = frequency * 2.0f;
        }

        return mix(1.0f, 2.0f * smoothstep(0.32f, 0.68f, sum / weights), ub.Patchiness);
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
            var centerPos = ub.CameraPosition + baseRay * FogCommon.FogDepthAt(ub.Distance, (cell.z + 0.5f) / size.z);

            var uv = (cell.xy + ubTemporal.Jitter.xy) / size.xy;
            var ray = ub.Forward + ub.Right * (uv.x * 2.0f - 1.0f) + ub.Up * (1.0f - uv.y * 2.0f);
            var stretch = length(ray);
            var direction = ray / stretch;
            var xyCellPerMetre = max(length(ub.Right) / size.x, length(ub.Up) / size.y) * 2.0f / stretch;
            var cellStart = FogCommon.FogDepthAt(ub.Distance, cell.z / size.z);
            var cellEnd = FogCommon.FogDepthAt(ub.Distance, (cell.z + 1.0f) / size.z);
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
                var bank = PatchAt(position, max(cellLength, activeMid * xyCellPerMetre));
                var cellDensity = bank * ub.Density * exp(min((ub.Height - position.y) * ub.InverseFalloff, 4.0f)) *
                                  AverageStartRamp(tStart, tEnd);

                var skySunLight = (ubSky.Light.rgb + ub.Ambient) * ub.SkyStrength;
                var lampScatter = vec3(0.0f);
                // A bit per light, and before them a bit per word that has any; see ClusterLightCullingShader.
                // Union the start and end clusters so lights near a cluster Z-boundary are never missed.
                var wordCount = (ubScene.LightCount + 31u) / 32u;
                var groupCount = (wordCount + 31u) / 32u;
                var stride = groupCount + wordCount;
                var startA = ShaderCommon.ClusterIndex(uv, activeCellStart, ubScene.ClusterCounts, ubScene.SliceNear,
                    ubScene.SliceFar) * stride;
                var startB = ShaderCommon.ClusterIndex(uv, cellEnd, ubScene.ClusterCounts, ubScene.SliceNear,
                    ubScene.SliceFar) * stride;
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
                                               (FogCommon.FogPhase(ub.Anisotropy, dot(direction, -normalize(lamp.Position))) * ub.SunStrength);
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
                                var phase = FogCommon.FogPhase(ub.Anisotropy, -sin(angle));
                                var weight = StartRamp(t) * exp(min((ub.Height - samplePos.y) * ub.InverseFalloff, 4.0f));
                                lampSum += falloff * phase * LampAt(lamp, samplePos) * weight * ShaderCommon.ConeShare(lamp.Cone, normalize(lamp.Position - samplePos));
                            }

                            var avgInScatter = (lampSum * dAngle / h) / cellLength;
                            lampScatter += lamp.Color * (avgInScatter * ub.LampStrength * ub.Density * bank);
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
