using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Shared fog depth mapping, phase function, and far-tail lookup used across fog and scene passes.</summary>
[GenerateWgsl]
public static partial class FogCommon
{
    /// <summary>The view depth a share of the way through the fog grid, from 0 to 1.</summary>
    public static f32 FogDepthAt(f32 distance, f32 share)
    {
        const f32 growth = 5.0f; // The last cells are about 2^5 times as deep as the first.
        return distance * (exp2(growth * share) - 1.0f) / (exp2(growth) - 1.0f);
    }

    /// <summary>The share of light that goes on at an angle (Henyey and Greenstein), per steradian.</summary>
    public static f32 FogPhase(f32 anisotropy, f32 cosine)
    {
        return (1.0f - anisotropy * anisotropy) /
               (12.56637061436f * pow(1.0f + anisotropy * anisotropy - 2.0f * anisotropy * cosine, 1.5f));
    }

    /// <summary>
    /// The fog up to a view depth: its light in rgb, how much gets through in alpha. Past the grid it has an exact
    /// solution, because neither shadows nor lamps count there.
    /// </summary>
    public static vec4 FogUpTo(FogUniforms ubFog, texture_3d<f32> uFog, sampler uSampler, vec3 skyAverage,
        vec2 ndc, f32 viewDepth)
    {
        // The inverse of FogDepthAt. A cell holds the fog up to its far end.
        const f32 growth = 5.0f;
        var share = log2(min(viewDepth / ubFog.Distance, 1.0f) * (exp2(growth) - 1.0f) + 1.0f) / growth;
        var size = textureDimensions(uFog);
        var fog = textureSampleLevel(uFog, uSampler,
            vec3(ndc * vec2(0.5f, -0.5f) + 0.5f, share - 0.5f / f32(size.z)), 0.0f);
        if (viewDepth <= ubFog.Distance)
        {
            return fog;
        }

        var ray = ubFog.Forward + ubFog.Right * ndc.x + ubFog.Up * ndc.y;
        var stretch = length(ray);
        var direction = ray / stretch;
        var endDistance = viewDepth * stretch;
        var startDistance = max(ubFog.Distance * stretch, ubFog.StartDistance);
        if (endDistance <= startDistance)
        {
            return fog;
        }

        var tail = FogAlong(ubFog, skyAverage, ubFog.CameraPosition + direction * startDistance, direction, startDistance,
            endDistance);
        return vec4(fog.rgb + tail.rgb * fog.a, fog.a * tail.a);
    }

    /// <summary>
    /// The fog on a straight way without shadows and lamps: its light in rgb, how much gets through in alpha.
    /// </summary>
    /// <param name="start">Where the way starts, <paramref name="startDistance"/> from the camera.</param>
    /// <param name="startDistance">How long the light's way from there to the camera is. The fog begins at
    /// <see cref="FogUniforms.StartDistance"/>.</param>
    public static vec4 FogAlong(FogUniforms ubFog, vec3 skyAverage, vec3 start, vec3 direction, f32 startDistance,
        f32 endDistance)
    {
        var density = ubFog.Density * exp(min((ubFog.Height - start.y) * ubFog.InverseFalloff, 4.0f));
        // The density along the ray is density * exp(-thinning * distance).
        var thinning = direction.y * ubFog.InverseFalloff;
        var distance = endDistance - startDistance;
        var depth = density * distance;
        if (abs(thinning * distance) > 1e-3f)
        {
            depth = density * (1.0f - exp(clamp(-thinning * distance, -60.0f, 60.0f))) / thinning;
        }

        var rampEnd = ubFog.StartDistance + ubFog.FadeDistance;
        if (startDistance < rampEnd && ubFog.FadeDistance > 0.0f)
        {
            var rampStop = min(endDistance, rampEnd);
            var rampSpan = rampStop - startDistance;
            var rampDepth = density * rampSpan;
            if (abs(thinning * rampSpan) > 1e-3f)
            {
                rampDepth = density * (1.0f - exp(clamp(-thinning * rampSpan, -60.0f, 60.0f))) / thinning;
            }

            var avgWeight = ((startDistance + rampStop) * 0.5f - ubFog.StartDistance) / ubFog.FadeDistance;
            depth = depth - rampDepth * (1.0f - avgWeight);
        }

        var through = exp(-min(depth, 60.0f));
        var phase = FogPhase(ubFog.Anisotropy, dot(direction, ubFog.ToSun));
        var light = ((skyAverage + ubFog.Ambient) * ubFog.SkyStrength +
                     ubFog.SunColor * (phase * ubFog.SunStrength)) * ubFog.Color;
        return vec4(light * (1.0f - through), through);
    }

    /// <summary>
    /// What a surface mirrors from <paramref name="distance"/> away, with the fog in between. The light that reaches the
    /// surface goes on through the fog to the camera, which <see cref="FogUpTo"/> adds.
    /// </summary>
    /// <param name="toSurface">From the camera to the surface, in metres.</param>
    public static vec3 FoggedReflection(FogUniforms ubFog, vec3 skyAverage, vec3 light, vec3 surface, vec3 direction,
        f32 toSurface, f32 distance)
    {
        if (ubFog.Distance <= 0.0f)
        {
            return light;
        }

        var clear = clamp(ubFog.StartDistance - toSurface, 0.0f, distance);
        var fog = FogAlong(ubFog, skyAverage, surface + direction * clear, direction, toSurface + clear, toSurface + distance);
        return light * fog.a + fog.rgb;
    }
}
