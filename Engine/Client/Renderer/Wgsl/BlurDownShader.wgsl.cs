using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// One step down in <see cref="Engine.Client.Renderer.Pipelines.BlurChain"/>: halves an image with 13 filtered reads, which
/// form five overlapping boxes (Jimenez, "Next Generation Post Processing in Call of Duty: Advanced Warfare"). A plain
/// average of 2x2 would make small bright spots flicker as they move from one texel to the next.
/// </summary>
[GenerateShader]
public partial class BlurDownShader
{
    public partial struct DownUniforms(
        // How much less a bright box counts than a dark one; 0 averages them evenly.
        f32 damping,
        // Linear brightness above which pixels contribute; 0 keeps all pixels (plain blur).
        f32 threshold,
        // Soft transition width as a share of threshold (0 = hard cutoff, 0.5 = smooth ramp).
        f32 knee,
        u32 padding0
    );

    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position,
        [Location(0)] vec2 uv
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private DownUniforms ub;

    [Group(0)] private readonly texture_2d<f32> uFiner = null!;
    [Group(0)] private readonly sampler uLinear = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var corner = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(corner * 2.0f - 1.0f, 0.0f, 1.0f), vec2f(corner.x, 1.0f - corner.y));
    }

    private vec4 Prefilter(vec4 color)
    {
        if (ub.Threshold <= 0.0f)
        {
            return color;
        }

        var brightness = max(color.r, max(color.g, color.b));
        var knee = ub.Threshold * ub.Knee;
        var soft = clamp(brightness - ub.Threshold + knee, 0.0f, 2.0f * knee);
        soft = soft * soft / max(4.0f * knee, 1e-5f);
        var contribution = max(soft, brightness - ub.Threshold) / max(brightness, 1e-5f);
        return vec4(color.rgb * contribution, color.a);
    }

    private vec4 Read(vec2 uv)
    {
        return Prefilter(textureSampleLevel(uFiner, uLinear, uv, 0.0f));
    }

    private f32 Weight(vec4 color)
    {
        return 1.0f / (1.0f + ub.Damping * dot(color.rgb, vec3(0.2126f, 0.7152f, 0.0722f)));
    }

    private vec4 Box(vec4 a, vec4 b, vec4 c, vec4 d)
    {
        var wa = Weight(a);
        var wb = Weight(b);
        var wc = Weight(c);
        var wd = Weight(d);
        return (a * wa + b * wb + c * wc + d * wd) / (wa + wb + wc + wd);
    }

    [FragmentShader]
    public vec4 fs_main(FullscreenVaryings v)
    {
        var size = textureDimensions(uFiner);
        var t = 1.0f / vec2f(f32(size.x), f32(size.y));
        var uv = v.Uv;

        var a = Read(uv + vec2f(-2.0f, -2.0f) * t);
        var b = Read(uv + vec2f(0.0f, -2.0f) * t);
        var c = Read(uv + vec2f(2.0f, -2.0f) * t);
        var d = Read(uv + vec2f(-2.0f, 0.0f) * t);
        var e = Read(uv);
        var f = Read(uv + vec2f(2.0f, 0.0f) * t);
        var g = Read(uv + vec2f(-2.0f, 2.0f) * t);
        var h = Read(uv + vec2f(0.0f, 2.0f) * t);
        var i = Read(uv + vec2f(2.0f, 2.0f) * t);
        var inner = Box(Read(uv + vec2f(-1.0f, -1.0f) * t), Read(uv + vec2f(1.0f, -1.0f) * t),
            Read(uv + vec2f(-1.0f, 1.0f) * t), Read(uv + vec2f(1.0f, 1.0f) * t));
        return inner * 0.5f + (Box(a, b, d, e) + Box(b, c, e, f) + Box(d, e, g, h) + Box(e, f, h, i)) * 0.125f;
    }
}
