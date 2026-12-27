using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>Puts the picture together: what is behind the focus, what is in it and what is before it.</summary>
[GenerateShader]
[WgslImport(typeof(DefocusUniforms))]
[WgslImport(typeof(FocusState))]
[WgslImport(typeof(DefocusCommon))]
public partial class DefocusMergeShader
{
    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private DefocusUniforms ub;

    [Group(0), BindingMode(BindingType.Uniform)]
    private FocusState ubFocus;

    [Group(0)] private readonly texture_2d<f32> uScene = null!;
    [Group(0)] private readonly texture_depth_2d uDepth = null!;
    [Group(0)] private readonly texture_2d<f32> uBlurredBehind = null!;
    [Group(0)] private readonly texture_2d<f32> uBlurredBefore = null!;
    [Group(0)] private readonly texture_2d<f32> uLamps = null!;
    [Group(0)] private readonly sampler uLinear = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    /// <summary>The average of 3x3 pixels around a place.</summary>
    private static vec4 Smooth(texture_2d<f32> image, sampler linear, vec2 uv, vec2 texel)
    {
        var offset = texel * 0.75f;
        return (textureSampleLevel(image, linear, uv + offset, 0.0f) + textureSampleLevel(image, linear, uv - offset, 0.0f) +
                textureSampleLevel(image, linear, uv + vec2(offset.x, -offset.y), 0.0f) +
                textureSampleLevel(image, linear, uv + vec2(-offset.x, offset.y), 0.0f)) * 0.25f;
    }

    [FragmentShader]
    public vec4 fs_main(FullscreenVaryings v)
    {
        var pixel = vec2i(floor(v.Position.xy));
        var uv = v.Position.xy / (ub.Size * 2.0f);
        var scene = textureLoad(uScene, pixel, 0);
        var color = scene.rgb;
        var radius = DefocusCommon.DiscRadius(ub, ubFocus.Nearness, textureLoad(uDepth, pixel, 0));
        var behind = Smooth(uBlurredBehind, uLinear, uv, 1.0f / ub.Size);
        if (behind.a > 0.01f)
        {
            var share = smoothstep(0.25f, 1.0f, radius);
            color = mix(color, behind.rgb / behind.a + textureSampleLevel(uLamps, uLinear, uv, 0.0f).rgb, share);
        }

        var before = Smooth(uBlurredBefore, uLinear, uv, 1.0f / ub.Size);
        // What is before the focus itself has nothing sharp to show through.
        var hidden = max(before.a, smoothstep(0.25f, 1.0f, -radius) * step(0.01f, before.a));
        color = mix(color, before.rgb / max(before.a, 0.01f), hidden);
        return vec4(color, scene.a);
    }
}
