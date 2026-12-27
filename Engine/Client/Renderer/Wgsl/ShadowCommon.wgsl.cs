using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment

/// <summary>
/// Shared sun cascade (PCSS + tinted glass) and point-light shadow sampling helpers.
/// </summary>
[GenerateWgsl]
public static partial class ShadowCommon
{
    public static mat4 CascadeMatrix(ShadowUniforms ubShadow, u32 cascade)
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

    /// <summary>Picks component <paramref name="cascade"/> of a per-cascade vector.</summary>
    public static f32 ForCascade(vec4 values, u32 cascade)
    {
        if (cascade == 0u)
        {
            return values.x;
        }

        if (cascade == 1u)
        {
            return values.y;
        }

        if (cascade == 2u)
        {
            return values.z;
        }

        return values.w;
    }

    /// <summary>
    /// The share of the sun's light that reaches <paramref name="P"/> in one cascade, per color. The receiver moves
    /// toward the light and, the more the light grazes it, along its normal, both in texels of the cascade, against acne.
    /// </summary>
    public static vec3 SampleCascade(ShadowUniforms ubShadow, texture_depth_2d_array uShadowMap,
        sampler_comparison uShadowSampler, texture_2d_array<f32> uGlassMap, sampler uGlassSampler,
        u32 cascade, vec3 P, vec3 geometricNormal, vec3 L, f32 turn, bool receiverIsGlass)
    {
        // Each sample lies this much further around the centre than the last (Vogel's spiral).
        const f32 goldenAngle = 2.39996323f;
        const f32 widest = 24.0f; // Texels; wider needs more samples than it is worth.
        const f32 steepest = 2.0f;
        const f32 searchCount = 16.0f;
        var texel = ForCascade(ubShadow.TexelWorldSize, cascade);
        var range = ForCascade(ubShadow.DepthRange, cascade);
        var cosine = clamp(dot(geometricNormal, L), 0.0f, 1.0f);
        var sine = sqrt(1.0f - cosine * cosine);
        var receiver = P + geometricNormal * (ubShadow.NormalOffset * texel * sine) + L * (ubShadow.DepthBias * texel);
        // Orthographic, so w is 1.
        var cascadeMatrix = CascadeMatrix(ubShadow, cascade);
        var clip = cascadeMatrix * vec4(receiver, 1.0f);
        var uv = clip.xy * vec2(0.5f, -0.5f) + 0.5f;
        var depth = min(clip.z, 1.0f);

        // How the depth of the receiver's plane changes over the map, so that samples away from its centre compare
        // against the plane there. In metres per metre first: the normal in the light's view, whose z faces the light.
        var width = texel / ubShadow.InverseMapSize;
        var lightNormal = (cascadeMatrix * vec4(geometricNormal, 0.0f)).xyz * vec3(width * 0.5f, width * 0.5f, -range);
        var slope = lightNormal.xy / max(lightNormal.z, 1e-3f);
        slope = slope * min(1.0f, steepest / max(length(slope), 1e-4f));
        var depthPerUv = slope * vec2(1.0f, -1.0f) * (width / range);

        var radius = f32(ubShadow.FilterRadius) + 0.5f;
        var reached = 1.0f;
        if (ubShadow.SunTangent > 0.0f)
        {
            var search = clamp(ubShadow.SunTangent * depth * range / texel, radius, widest);
            var size = i32(round(1.0f / ubShadow.InverseMapSize));
            var distanceSum = 0.0f;
            var blockers = 0.0f;
            for (var i = 0.5f; i < searchCount; i += 1.0f)
            {
                var angle = i * goldenAngle + turn;
                var offset = vec2(cos(angle), sin(angle)) * (i / searchCount * search * ubShadow.InverseMapSize);
                var at = clamp(vec2i(floor((uv + offset) * f32(size))), vec2i(0), vec2i(size - 1));
                var centre = (vec2f(at) + 0.5f) * ubShadow.InverseMapSize;
                var above = depth + dot(depthPerUv, centre - uv) - textureLoad(uShadowMap, at, cascade, 0);
                if (above > 0.0f)
                {
                    distanceSum += above;
                    blockers += 1.0f;
                }
            }

            if (blockers == searchCount)
            {
                return vec3(0.0f);
            }

            reached = 1.0f - min(blockers, 1.0f);
            radius = clamp(ubShadow.SunTangent * distanceSum / max(blockers, 1.0f) * range / texel, radius, widest);
        }
        else
        {
            reached = 0.0f;
        }

        if (reached == 0.0f)
        {
            var count = floor(clamp(radius * 5.0f, 9.0f, 40.0f));
            var sum = 0.0f;
            for (var i = 0.5f; i < count; i += 1.0f)
            {
                var angle = i * goldenAngle + turn;
                var offset = vec2(cos(angle), sin(angle)) * (sqrt(i / count) * radius * ubShadow.InverseMapSize);
                sum += textureSampleCompareLevel(uShadowMap, uShadowSampler, uv + offset, cascade, depth + dot(depthPerUv, offset));
            }

            reached = sum / count;
        }

        var light = vec3(reached);
        if (reached > 0.0f && (ubShadow.GlassCascades & (1u << (i32)cascade)) != 0u)
        {
            // Alpha is how far the glass nearest to the sun is above the map's far end. The receiver's plane runs
            // through every sample, so only glass itself needs a bias, against its own tint: a sample sees texels up
            // to two of the shadow map's away. The factor covers the 16-bit float.
            const f32 glassSearchCount = 8.0f;
            const f32 glassCount = 12.0f;
            var height = 1.0f - depth;
            var lowest = height * 1.001f;
            if (receiverIsGlass)
            {
                lowest += texel * 2.0f * (1.0f + length(slope)) / range;
            }

            var highest = 0.0f;
            // Everything the search finds; where that is all the same there is no edge to soften.
            var least = vec4(1.0f);
            var most = vec4(0.0f);
            var search = clamp(ubShadow.SunTangent * depth * range / texel, radius, widest);
            for (var i = 0.5f; i < glassSearchCount; i += 1.0f)
            {
                var angle = i * goldenAngle + turn;
                var offset = vec2(cos(angle), sin(angle)) * (i / glassSearchCount * search * ubShadow.InverseMapSize);
                var glass = textureSampleLevel(uGlassMap, uGlassSampler, uv + offset, cascade, 0.0f);
                glass.a += dot(depthPerUv, offset); // Against the plane: as if the receiver were at one height.
                highest = max(highest, glass.a);
                least = min(least, glass);
                most = max(most, glass);
            }

            if (least.a > lowest && length(most.rgb - least.rgb) < 0.004f)
            {
                light = light * most.rgb;
            }
            else if (highest > lowest)
            {
                // Light and tint belong together: what comes past the edge of a pane is often held back by its frame,
                // and must not count as white light then.
                var glassRadius = clamp(ubShadow.SunTangent * (highest - height) * range / texel, 2.0f, widest);
                var tint = vec3(0.0f);
                var passed = 0.0f;
                for (var i = 0.5f; i < glassCount; i += 1.0f)
                {
                    var angle = i * goldenAngle + turn;
                    var offset = vec2(cos(angle), sin(angle)) * (sqrt(i / glassCount) * glassRadius * ubShadow.InverseMapSize);
                    var onPlane = dot(depthPerUv, offset);
                    // Where nothing passes at all, the small share keeps the plain average.
                    var share = 0.001f + textureSampleCompareLevel(uShadowMap, uShadowSampler, uv + offset, cascade, depth + onPlane);
                    var heights = textureGather(3, uGlassMap, uGlassSampler, uv + offset, cascade);
                    var top = max(max(heights.x, heights.y), max(heights.z, heights.w));
                    if (top + onPlane > lowest)
                    {
                        // The filter mixes in white and height 0 where there is no glass, so the height tells how much.
                        // Taken out again, a pane reaches a little under its frame instead of ending in a white line.
                        var glass = textureSampleLevel(uGlassMap, uGlassSampler, uv + offset, cascade, 0.0f);
                        var covered = glass.a / top;
                        if (covered > 0.1f)
                        {
                            tint += clamp((glass.rgb - 1.0f) / covered + 1.0f, vec3(0.0f), vec3(1.0f)) * share;
                        }
                        else
                        {
                            tint += vec3(share);
                        }
                    }
                    else
                    {
                        tint += vec3(share);
                    }

                    passed += share;
                }

                light = light * tint / passed;
            }
        }

        return light;
    }

    /// <summary>
    /// The share of the sun's light reaching <paramref name="P"/>: from the first cascade whose slice holds the
    /// view depth, faded into the next cascade (or into full light after the last) over the end of its slice.
    /// </summary>
    public static vec3 SunShadow(ShadowUniforms ubShadow, texture_depth_2d_array uShadowMap,
        sampler_comparison uShadowSampler, texture_2d_array<f32> uGlassMap, sampler uGlassSampler,
        vec3 P, vec3 geometricNormal, vec3 L, f32 viewDepth, f32 turn, bool receiverIsGlass)
    {
        var count = ubShadow.CascadeCount;
        if (ubShadow.Enabled == 0u)
        {
            return vec3(1.0f);
        }

        var cascade = count;
        for (var c = 0u; c < count; c++)
        {
            if (cascade == count && viewDepth < ForCascade(ubShadow.SplitFar, c))
            {
                cascade = c;
            }
        }

        if (cascade == count)
        {
            return vec3(1.0f);
        }

        var sliceStart = 0.0f;
        if (cascade > 0u)
        {
            sliceStart = ForCascade(ubShadow.SplitFar, cascade - 1u);
        }

        var sliceEnd = ForCascade(ubShadow.SplitFar, cascade);
        var shadow = SampleCascade(ubShadow, uShadowMap, uShadowSampler, uGlassMap, uGlassSampler,
            cascade, P, geometricNormal, L, turn, receiverIsGlass);
        var fade = (sliceEnd - viewDepth) / max((sliceEnd - sliceStart) * ubShadow.BlendFraction, 1e-4f);
        if (fade < 1.0f)
        {
            var next = vec3(1.0f);
            if (cascade + 1u < count)
            {
                next = SampleCascade(ubShadow, uShadowMap, uShadowSampler, uGlassMap, uGlassSampler,
                    cascade + 1u, P, geometricNormal, L, turn, receiverIsGlass);
            }

            shadow = mix(next, shadow, clamp(fade, 0.0f, 1.0f));
        }

        return shadow;
    }

    /// <summary>The share of a point light that reaches a point past whatever its shadow map holds.</summary>
    public static f32 PointShadow(LightData light, texture_depth_cube_array uLightShadows1,
        texture_depth_cube_array uLightShadows2, texture_depth_cube_array uLightShadows3,
        sampler_comparison uLightShadowSampler, vec3 P, vec3 geometricNormal, f32 turn)
    {
        const f32 near = 0.05f; // LightShadowPipeline.Near
        // In texels. The normal offset covers the blur and the width of the hardware filter on steep surfaces.
        const f32 narrow = 1.5f;
        const f32 depthBias = 1.0f;
        const f32 goldenAngle = 2.39996323f;
        var fromLight = P - light.ShadowOrigin;
        var texel = light.ShadowTexel * max(abs(fromLight.x), max(abs(fromLight.y), abs(fromLight.z)));
        var cosine = clamp(-dot(normalize(fromLight), geometricNormal), 0.0f, 1.0f);
        var blur = narrow;
        var taps = 4u;
        if (light.ShadowBlur > 0.0f)
        {
            // So many that the turn from pixel to pixel can't be seen, also on skin and without a filter over time.
            blur = max(light.ShadowBlur / texel, narrow);
            taps = 24u;
        }

        fromLight += geometricNormal * (texel * (blur + narrow) * sqrt(1.0f - cosine * cosine));
        var side = vec3(1.0f, 0.0f, 0.0f);
        if (abs(fromLight.x) > abs(fromLight.y))
        {
            side = vec3(0.0f, 1.0f, 0.0f);
        }

        var tangent = normalize(cross(side, fromLight));
        var bitangent = normalize(cross(fromLight, tangent));
        var lit = 0.0f;
        for (var i = 0u; i < taps; i++)
        {
            var angle = turn + 1.57079632679f * f32(i);
            var reach = texel * blur;
            if (taps > 4u)
            {
                angle = turn + goldenAngle * f32(i);
                reach = reach * sqrt((f32(i) + 0.5f) / f32(taps));
            }

            var toTap = fromLight + (tangent * cos(angle) + bitangent * sin(angle)) * reach;
            // A cube face measures depth along its axis.
            var distance = max(abs(toTap.x), max(abs(toTap.y), abs(toTap.z))) - texel * depthBias;
            // 0 past the reach, which passes where the map is empty.
            var depth = max(near * (light.ShadowReach / max(distance, near) - 1.0f) / (light.ShadowReach - near), 0.0f);
            if (light.ShadowMap == 1u)
            {
                lit += textureSampleCompareLevel(uLightShadows1, uLightShadowSampler, toTap, light.ShadowIndex, depth);
            }
            else if (light.ShadowMap == 2u)
            {
                lit += textureSampleCompareLevel(uLightShadows2, uLightShadowSampler, toTap, light.ShadowIndex, depth);
            }
            else
            {
                lit += textureSampleCompareLevel(uLightShadows3, uLightShadowSampler, toTap, light.ShadowIndex, depth);
            }
        }

        return mix(1.0f, lit / f32(taps), light.ShadowStrength);
    }
}
