using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Puts the fog before the lit scene and the sky, the transparent layer over both, in linear light, and applies the
/// exposure: the whole picture before any post processing. Transparent surfaces already have the fog before them in.
/// </summary>
/// <remarks>
/// The result is premultiplied, like the lit scene: its alpha is how much of the pixel geometry covers (0 or 1 for
/// deferred, the resolved sample coverage for multisampled Forward+). With a sky it is 1 everywhere.
/// </remarks>
[GenerateShader]
public partial class SceneMergeShader
{
    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position,
        [Location(0)] vec2 ndc
    );

    public partial struct Uniforms(
        // The view direction at the middle of the screen, and what going to its right and top edge adds to it.
        vec4 forward,
        vec4 right,
        vec4 up,
        vec3 toSun,
        // Half the angle the sun spans, in radians.
        f32 sunRadius,
        vec3 sunRadiance,
        // 1 puts the sky behind the scene, 0 nothing.
        u32 skyEnabled,
        // The view depth is depthScale / (depth + depthOffset).
        f32 depthScale,
        f32 depthOffset,
        // How many of uSampleDepths count for a pixel; with 1 uDepth does instead.
        u32 depthSamples,
        u32 padding0
    );

    /// <summary>The layout of <see cref="FogScatterShader.FogUniforms"/>.</summary>
    public partial struct FogUniforms(
        vec3 cameraPosition,
        f32 density,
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
        vec3 ambient,
        f32 skyStrength,
        f32 startDistance,
        f32 fadeDistance,
        f32 padding0,
        f32 padding1
    );

    /// <summary>The first of <see cref="PbrForwardShader.SkyDiffuseUniforms"/>: the sky's average.</summary>
    public partial struct SkyAverage(
        vec4 c0
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    public Uniforms ub;

    /// <summary>The layout of <see cref="ExposureShader.ExposureState"/>.</summary>
    public partial struct ExposureState(
        f32 exposure,
        f32 luminance,
        f32 target,
        f32 padding
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private ExposureState ubExposure;

    [Group(0)] private readonly texture_2d<f32> uColor = null!;
    [Group(0)] private readonly texture_2d<f32> uAccum = null!;
    [Group(0)] private readonly texture_2d<f32> uReveal = null!;
    [Group(0)] private readonly texture_cube<f32> uSky = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uSkySampler = null!;

    [Group(0)] private readonly texture_depth_2d uDepth = null!;
    [Group(0)] private readonly texture_depth_multisampled_2d uSampleDepths = null!;

    [Group(0), BindingMode(BindingType.Uniform)]
    private FogUniforms ubFog;

    // See FogIntegrateShader.
    [Group(0)] private readonly texture_3d<f32> uFog = null!;

    [Group(0), BindingMode(BindingType.Uniform)]
    private SkyAverage ubSky;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var ndc = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u)) * 2.0f - 1.0f;
        return new FullscreenVaryings(vec4f(ndc, 0.0f, 1.0f), ndc);
    }

    /// <summary>The sky and the sun behind a point of the screen.</summary>
    private vec3 Sky(vec2 ndc)
    {
        var direction = normalize(ub.Forward.xyz + ub.Right.xyz * ndc.x + ub.Up.xyz * ndc.y);
        // The chord is as good as the angle for something this small, and more precise than its cosine.
        var fromSun = length(direction - ub.ToSun);
        var disc = clamp((ub.SunRadius - fromSun) / max(fwidth(fromSun), 1e-6f) + 0.5f, 0.0f, 1.0f);
        return textureSampleLevel(uSky, uSkySampler, direction, 0.0f).rgb +
               ub.SunRadiance * (disc * step(0.0f, direction.y));
    }

    /// <summary>
    /// The fog up to a view depth: its light in rgb, how much gets through in alpha. Past the grid it has an exact
    /// solution, because neither shadows nor lamps count there.
    /// </summary>
    private vec4 FogUpTo(vec2 ndc, f32 viewDepth)
    {
        // The inverse of FogScatterShader.DepthAt. A cell holds the fog up to its far end.
        const f32 growth = 5.0f;
        var share = log2(min(viewDepth / ubFog.Distance, 1.0f) * (exp2(growth) - 1.0f) + 1.0f) / growth;
        var size = textureDimensions(uFog);
        var fog = textureSampleLevel(uFog, uSkySampler,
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

        var startHeight = ubFog.CameraPosition.y + direction.y * startDistance;
        var density = ubFog.Density * exp(min((ubFog.Height - startHeight) * ubFog.InverseFalloff, 4.0f));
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
        var g = ubFog.Anisotropy;
        var phase = (1.0f - g * g) / (12.56637061436f * pow(1.0f + g * g - 2.0f * g * dot(direction, ubFog.ToSun), 1.5f));
        var light = ((ubSky.C0.rgb + ubFog.Ambient) * ubFog.SkyStrength +
                     ubFog.SunColor * (phase * ubFog.SunStrength)) * ubFog.Color;
        return vec4(fog.rgb + light * (fog.a * (1.0f - through)), fog.a * through);
    }

    /// <summary>
    /// The fog before the scene in a pixel: the average over its samples, or edges would show in fog as if they weren't
    /// multisampled.
    /// </summary>
    private vec4 SceneFog(vec2 ndc, ivec2 pixel)
    {
        if (ub.DepthSamples == 1u)
        {
            return FogUpTo(ndc, ub.DepthScale / (textureLoad(uDepth, pixel, 0) + ub.DepthOffset));
        }

        var sum = vec4(0.0f);
        var covered = 0.0f;
        var lastDepth = 0.0f;
        var last = vec4(0.0f, 0.0f, 0.0f, 1.0f);
        for (var i = 0u; i < ub.DepthSamples; i++)
        {
            var depth = textureLoad(uSampleDepths, pixel, i32(i));
            if (depth > 0.0f)
            {
                // Most pixels show a single surface.
                if (abs(depth - lastDepth) > 0.02f * depth)
                {
                    last = FogUpTo(ndc, ub.DepthScale / (depth + ub.DepthOffset));
                    lastDepth = depth;
                }

                sum += last;
                covered += 1.0f;
            }
        }

        return sum / max(covered, 1.0f);
    }

    [FragmentShader]
    public vec4 fs_main(FullscreenVaryings v)
    {
        var pixel = vec2i(floor(v.Position.xy));
        var color = textureLoad(uColor, pixel, 0);
        var accum = textureLoad(uAccum, pixel, 0);
        var reveal = textureLoad(uReveal, pixel, 0);

        // Weighted blended OIT: the average transparent color, Sum(C*A*W) / Sum(A*W), covering 1 - Product(1 - A).
        var avgTransparentColor = accum.rgb / max(accum.a, 1e-5f);
        var totalOpacity = 1.0f - reveal.r;

        // Scene and sky, premultiplied; coverage is what of the pixel they cover.
        var lit = color.rgb;
        var coverage = color.a;
        var sky = Sky(v.Ndc);
        if (ubFog.Distance > 0.0f)
        {
            if (coverage > 0.0f)
            {
                var fog = SceneFog(v.Ndc, pixel);
                lit = lit * fog.a + fog.rgb * coverage;
            }

            if (coverage < 1.0f)
            {
                var skyFog = FogUpTo(v.Ndc, 1e6f);
                sky = sky * skyFog.a + skyFog.rgb;
            }
        }

        if (ub.SkyEnabled != 0u)
        {
            lit += sky * (1.0f - coverage);
            coverage = 1.0f;
        }

        lit = avgTransparentColor * totalOpacity + lit * (1.0f - totalOpacity);
        coverage = totalOpacity + coverage * (1.0f - totalOpacity);

        // The sun is brighter than half floats hold, and one infinite pixel would blur over the whole picture.
        return vec4(clamp(lit * ubExposure.Exposure, vec3(0.0f), vec3(60000.0f)), coverage);
    }
}
