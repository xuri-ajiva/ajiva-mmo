using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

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
[WgslImport(typeof(SkyAverage))]
[WgslImport(typeof(ExposureState))]
[WgslImport(typeof(FogUniforms))]
[WgslImport(typeof(FogCommon))]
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
        // 1 adds uParticleLight on top of the merged scene, 0 skips it.
        u32 particleLightEnabled
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    public Uniforms ub;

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

    [Group(0)] private readonly texture_2d<f32> uParticleLight = null!;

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
    /// The fog before the scene in a pixel: the average over its samples, or edges would show in fog as if they weren't
    /// multisampled.
    /// </summary>
    private vec4 SceneFog(vec2 ndc, ivec2 pixel)
    {
        if (ub.DepthSamples == 1u)
        {
            return FogCommon.FogUpTo(ubFog, uFog, uSkySampler, ubSky.Light.rgb, ndc,
                ub.DepthScale / (textureLoad(uDepth, pixel, 0) + ub.DepthOffset));
        }

        var sum = vec4(0.0f);
        var covered = 0.0f;
        var lastDepth = 0.0f;
        var maxSampleDepth = 0.0f;
        var last = vec4(0.0f, 0.0f, 0.0f, 1.0f);
        // The visibility buffer can have several texels for a pixel.
        var across = textureDimensions(uSampleDepths).x / textureDimensions(uDepth).x;
        for (var i = 0u; i < ub.DepthSamples * across * across; i++)
        {
            var texel = i / ub.DepthSamples;
            var depth = textureLoad(uSampleDepths, pixel * i32(across) + vec2i(i32(texel % across), i32(texel / across)),
                i32(i % ub.DepthSamples));
            if (depth > 0.0f)
            {
                maxSampleDepth = max(maxSampleDepth, depth);
                // Most pixels show a single surface.
                if (abs(depth - lastDepth) > 0.02f * depth)
                {
                    last = FogCommon.FogUpTo(ubFog, uFog, uSkySampler, ubSky.Light.rgb, ndc,
                        ub.DepthScale / (depth + ub.DepthOffset));
                    lastDepth = depth;
                }

                sum += last;
                covered += 1.0f;
            }
        }

        // Single-sampled solid particles write only to uDepth (reverse-Z: nearer = larger). When a solid particle sits
        // over sky (covered == 0) or closer than every MSAA geometry sample, evaluate fog at its depth instead.
        var singleDepth = textureLoad(uDepth, pixel, 0);
        if (singleDepth > 0.0f && (covered == 0.0f || singleDepth > maxSampleDepth + 1e-5f))
        {
            return FogCommon.FogUpTo(ubFog, uFog, uSkySampler, ubSky.Light.rgb, ndc,
                ub.DepthScale / (singleDepth + ub.DepthOffset));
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
                var skyFog = FogCommon.FogUpTo(ubFog, uFog, uSkySampler, ubSky.Light.rgb, v.Ndc, 1e6f);
                sky = sky * skyFog.a + skyFog.rgb;
            }
        }

        if (ub.SkyEnabled != 0u)
        {
            lit += sky * (1.0f - coverage);
            coverage = 1.0f;
        }

        lit = avgTransparentColor * totalOpacity + lit * (1.0f - totalOpacity);
        if (ub.ParticleLightEnabled != 0u)
        {
            lit += textureLoad(uParticleLight, pixel, 0).rgb;
        }

        coverage = totalOpacity + coverage * (1.0f - totalOpacity);

        // The sun is brighter than half floats hold, and one infinite pixel would blur over the whole picture.
        return vec4(clamp(lit * ubExposure.Exposure, vec3(0.0f), vec3(60000.0f)), coverage);
    }
}
