using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Puts the transparent layer over the lit scene and the sky behind both, in linear light, and applies the exposure: the
/// whole picture before any post processing.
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
        u32 skyEnabled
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

        // Transparent over opaque, both premultiplied; coverage is what of the pixel either covers.
        var lit = avgTransparentColor * totalOpacity + color.rgb * (1.0f - totalOpacity);
        var coverage = totalOpacity + color.a * (1.0f - totalOpacity);

        var sky = Sky(v.Ndc);
        if (ub.SkyEnabled != 0u)
        {
            lit += sky * (1.0f - coverage);
            coverage = 1.0f;
        }

        // The sun is brighter than half floats hold, and one infinite pixel would blur over the whole picture.
        return vec4(clamp(lit * ubExposure.Exposure, vec3(0.0f), vec3(60000.0f)), coverage);
    }
}
