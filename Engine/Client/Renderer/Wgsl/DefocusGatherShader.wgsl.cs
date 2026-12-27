using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Collects for every pixel what of the pixels around it reaches it with its disc, behind the focus and before it
/// separately. The pixels it looks at lie on a spiral, and each stands for the area around it, from a smaller copy of the
/// picture: that needs no noise, which without averaging over frames would show.
/// </summary>
[GenerateShader]
[WgslImport(typeof(DefocusUniforms))]
public partial class DefocusGatherShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private DefocusUniforms ub;

    [Group(0)] private readonly texture_2d<f32> uHalf = null!;
    // Of uHalf, from half its size on.
    [Group(0)] private readonly texture_2d<f32> uHalfPyramid = null!;
    // From DefocusReachShader.
    [Group(0)] private readonly texture_2d<f32> uReach = null!;
    // From DefocusSplitShader, and smaller copies of them, the first of half their size.
    [Group(0)] private readonly texture_2d<f32> uBehind = null!;
    [Group(0)] private readonly texture_2d<f32> uBehindPyramid = null!;
    [Group(0)] private readonly texture_2d<f32> uBefore = null!;
    [Group(0)] private readonly texture_2d<f32> uBeforePyramid = null!;
    [Group(0)] private readonly sampler uLinear = null!;
    [Group(0)] private readonly texture_storage_2d<rgba16float, write> uBlurredBehind = null!;
    [Group(0)] private readonly texture_storage_2d<rgba16float, write> uBlurredBefore = null!;

    private vec4 Behind(vec2 uv, f32 level)
    {
        if (level < 1.0f)
        {
            return mix(textureSampleLevel(uBehind, uLinear, uv, 0.0f), textureSampleLevel(uBehindPyramid, uLinear, uv, 0.0f), level);
        }

        return textureSampleLevel(uBehindPyramid, uLinear, uv, level - 1.0f);
    }

    private vec4 Before(vec2 uv, f32 level)
    {
        if (level < 1.0f)
        {
            return mix(textureSampleLevel(uBefore, uLinear, uv, 0.0f), textureSampleLevel(uBeforePyramid, uLinear, uv, 0.0f), level);
        }

        return textureSampleLevel(uBeforePyramid, uLinear, uv, level - 1.0f);
    }

    /// <summary>The average radius of the discs of the same pixels.</summary>
    private f32 RadiusAt(vec2 uv, f32 level)
    {
        if (level < 1.0f)
        {
            return mix(textureSampleLevel(uHalf, uLinear, uv, 0.0f).a, textureSampleLevel(uHalfPyramid, uLinear, uv, 0.0f).a, level);
        }

        return textureSampleLevel(uHalfPyramid, uLinear, uv, level - 1.0f).a;
    }

    /// <summary>A place on a spiral that fills the unit disc evenly.</summary>
    private static vec2 OnDisc(u32 i, u32 count)
    {
        const f32 goldenAngle = 2.39996323f;
        var angle = f32(i) * goldenAngle;
        return vec2(cos(angle), sin(angle)) * sqrt((f32(i) + 0.5f) / f32(count));
    }

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        const u32 most = 64u;
        const u32 soft = 8u;
        const f32 overlap = 2.5f; // Of the areas that the places on the spiral stand for, so that they don't show.
        var size = textureDimensions(uHalf);
        if (id.x < size.x && id.y < size.y)
        {
            var pixel = vec2f(id.xy) + 0.5f;
            var texel = 1.0f / vec2f(size);
            var own = textureLoad(uHalf, id.xy, 0).a;
            var isSoft = ub.Blur == 0u; // DefocusBlur.Soft
            var count = most;
            if (isSoft)
            {
                count = soft;
            }

            var behind = vec4(0.0f);
            if (own > 0.25f)
            {
                var radius = max(own, 1.0f);
                // Pixels between two places on the spiral, and with that the level that has one texel for them.
                var level = max(log2(radius * sqrt(overlap * 3.14159265f / f32(count))), 0.0f);
                var softness = exp2(level);
                for (var i = 0u; i < count; i++)
                {
                    var place = OnDisc(i, count);
                    var at = pixel + place * radius;
                    var share = exp(-2.0f * dot(place, place));
                    if (!isSoft)
                    {
                        // Whether its disc reaches this pixel.
                        share = clamp((RadiusAt(at * texel, level) - length(place) * radius) / softness + 1.0f, 0.0f, 1.0f);
                    }

                    behind += Behind(at * texel, level) * share;
                }

                behind = behind / max(behind.a, 1e-4f);
            }

            var before = vec4(0.0f);
            var reach = textureLoad(uReach, id.xy / 8u, 0).r;
            if (reach > 0.5f)
            {
                var level = max(log2(reach * sqrt(overlap * 3.14159265f / f32(count))), 0.0f);
                var softness = exp2(level);
                for (var i = 0u; i < count; i++)
                {
                    var offset = OnDisc(i, count) * reach;
                    var at = pixel + offset;
                    var other = max(-RadiusAt(at * texel, level), 0.0f);
                    // Its light, and how much it hides, spread over the area of its disc.
                    var share = clamp((other - length(offset)) / softness + 1.0f, 0.0f, 1.0f) * reach * reach /
                                (f32(count) * (other + 0.5f * softness) * (other + 0.5f * softness));
                    before += Before(at * texel, level) * share;
                }

                before = before / max(before.a, 1.0f);
            }

            textureStore(uBlurredBehind, id.xy, behind);
            textureStore(uBlurredBefore, id.xy, before);
        }
    }
}
