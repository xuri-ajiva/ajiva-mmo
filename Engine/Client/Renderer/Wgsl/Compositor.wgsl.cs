using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Adds the bloom to the exposed scene, does what a camera would (see <see cref="Engine.Client.Renderer.CameraLook"/>), tone maps it,
/// encodes sRGB for the screen, and then blends it over a checkerboard, which
/// shows where there is no sky, and puts the overlay on top; the colors of both are already meant for the screen.
/// </summary>
/// <remarks>
/// Scene and bloom are premultiplied by coverage, see <see cref="SceneMergeShader"/>, so silhouettes against the
/// checkerboard stay smooth.
/// </remarks>
[GenerateShader]
[WgslImport(typeof(ParticleCommon))]
public partial class CompositorShader
{
    public partial struct CompositeVaryings(
        [Builtin("position")] vec4 position
    );

    public partial struct Uniforms(
        u32 toneMapper,
        f32 bloomStrength,
        // See Engine.Client.Renderer.ColorGrading; both 1 for none.
        f32 contrast,
        f32 saturation,
        // Multiplies linear light.
        vec4 whiteBalance,
        // See Engine.Client.Renderer.CameraLook; all 0 for none.
        f32 vignette,
        f32 fringe,
        f32 sharpness,
        f32 grain,
        u32 grainSeed,
        f32 blackPoint,
        f32 softness,
        f32 padding1
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    public Uniforms ub;

    [Group(0)] private readonly texture_2d<f32> uScene = null!;
    [Group(0)] private readonly texture_2d<f32> uBloom = null!;
    [Group(0)] private readonly sampler uLinear = null!;
    [Group(0)] private readonly texture_2d<f32> uOverlay = null!;

    [VertexShader]
    public CompositeVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        // A triangle over the whole screen.
        var corner = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new CompositeVaryings(vec4f(corner * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    /// <summary>Khronos PBR Neutral: keeps base colors as they are up to 0.8, then rolls highlights off to white.</summary>
    private vec3 PbrNeutral(vec3 color)
    {
        const f32 startCompression = 0.8f - 0.04f;
        const f32 desaturation = 0.15f;
        var x = min(color.r, min(color.g, color.b));
        var offset = select(0.04f, x - 6.25f * x * x, x < 0.08f);
        var shifted = color - offset;
        var peak = max(shifted.r, max(shifted.g, shifted.b));
        if (peak < startCompression)
        {
            return shifted;
        }

        const f32 d = 1.0f - startCompression;
        var newPeak = 1.0f - d * d / (peak + d - startCompression);
        var compressed = shifted * (newPeak / peak);
        var g = 1.0f - 1.0f / (desaturation * (peak - newPeak) + 1.0f);
        return mix(compressed, vec3(newPeak), g);
    }

    /// <summary>
    /// AgX with Benjamin Wrensch's polynomial fit of its contrast curve. Desaturates bright colors towards white like
    /// film. Its curve ends in display values; the 2.2 power turns them back into linear for the shared sRGB encode.
    /// </summary>
    private vec3 AgX(vec3 color)
    {
        const f32 minEv = -12.47393f;
        const f32 maxEv = 4.026069f;
        var inset = mat3x3f(
            vec3(0.842479062253094f, 0.0423282422610123f, 0.0423756549057051f),
            vec3(0.0784335999999992f, 0.878468636469772f, 0.0784336f),
            vec3(0.0792237451477643f, 0.0791661274605434f, 0.879142973793104f));
        var outset = mat3x3f(
            vec3(1.19687900512017f, -0.0528968517574562f, -0.0529716355144438f),
            vec3(-0.0980208811401368f, 1.15190312990417f, -0.0980434501171241f),
            vec3(-0.0990297440797205f, -0.0989611768448433f, 1.15107367264116f));

        var v = inset * max(color, vec3(1e-10f));
        v = clamp(log2(v), vec3(minEv), vec3(maxEv));
        v = (v - minEv) / (maxEv - minEv);
        var v2 = v * v;
        var v4 = v2 * v2;
        v = 15.5f * v4 * v2 - 40.14f * v4 * v + 31.96f * v4 - 6.868f * v2 * v + 0.4298f * v2 + 0.1191f * v - 0.00232f;
        v = outset * v;
        return pow(max(v, vec3(0.0f)), vec3(2.2f));
    }

    private f32 SrgbEncode(f32 linear)
    {
        var c = clamp(linear, 0.0f, 1.0f);
        return select(1.055f * pow(c, 1.0f / 2.4f) - 0.055f, 12.92f * c, c <= 0.0031308f);
    }

    private vec3 ToScreen(vec3 exposed)
    {
        vec3 mapped;
        if (ub.ToneMapper == 1u) // Engine.Client.Renderer.ToneMapper.PbrNeutral
        {
            mapped = PbrNeutral(exposed);
        }
        else if (ub.ToneMapper == 2u) // Engine.Client.Renderer.ToneMapper.AgX
        {
            mapped = AgX(exposed);
        }
        else
        {
            mapped = exposed;
        }

        var screen = vec3(SrgbEncode(mapped.r), SrgbEncode(mapped.g), SrgbEncode(mapped.b));
        screen = clamp((screen - ub.BlackPoint) / (1.0f - ub.BlackPoint), vec3(0.0f), vec3(1.0f));
        if (ub.Contrast != 1.0f || ub.Saturation != 1.0f)
        {
            screen = pow(screen, vec3(max(ub.Contrast, 0.01f)));
            var gray = dot(screen, vec3(0.2126f, 0.7152f, 0.0722f));
            screen = clamp(gray + (screen - gray) * ub.Saturation, vec3(0.0f), vec3(1.0f));
        }

        return screen;
    }

    /// <summary>About how bright a pixel looks from 0 to 1, however bright its light is.</summary>
    private f32 Perceived(ivec2 pixel, ivec2 last)
    {
        var luminance = dot(textureLoad(uScene, clamp(pixel, vec2i(0), last), 0).rgb, vec3(0.2126f, 0.7152f, 0.0722f));
        return sqrt(max(luminance, 0.0f) / (1.0f + max(luminance, 0.0f)));
    }

    /// <summary>How much brighter a pixel looks than those around it, within limits.</summary>
    private f32 Detail(ivec2 pixel, ivec2 last)
    {
        var around = Perceived(pixel + vec2i(1, 0), last) + Perceived(pixel - vec2i(1, 0), last)
            + Perceived(pixel + vec2i(0, 1), last) + Perceived(pixel - vec2i(0, 1), last);
        return clamp(Perceived(pixel, last) - around * 0.25f, -0.08f, 0.08f);
    }

    /// <summary>
    /// The pixel mixed with its neighbors, along an edge rather than across it. Of display colors: averaged light has the
    /// brightest sample win, and dark hair in front of a lamp keeps its steps.
    /// </summary>
    /// <param name="bloom">That of the pixel itself, for all.</param>
    /// <param name="gain">What the light is multiplied by after the bloom.</param>
    private vec3 Softened(vec3 shown, ivec2 pixel, ivec2 last, vec3 bloom, vec3 gain)
    {
        var topLeft = Perceived(pixel + vec2i(-1, -1), last);
        var topRight = Perceived(pixel + vec2i(1, -1), last);
        var bottomLeft = Perceived(pixel + vec2i(-1, 1), last);
        var bottomRight = Perceived(pixel + vec2i(1, 1), last);
        var right = topRight + bottomRight + 2.0f * Perceived(pixel + vec2i(1, 0), last);
        var left = topLeft + bottomLeft + 2.0f * Perceived(pixel - vec2i(1, 0), last);
        var bottom = bottomLeft + bottomRight + 2.0f * Perceived(pixel + vec2i(0, 1), last);
        var top = topLeft + topRight + 2.0f * Perceived(pixel - vec2i(0, 1), last);
        var slope = vec2f(right - left, bottom - top) * 0.25f;
        var steep = length(slope);
        var across = slope / max(steep, 1e-4f);
        var edge = clamp(steep * 4.0f - 0.2f, 0.0f, 1.0f);
        var sum = shown;
        var weights = 1.0f;
        for (var i = 0; i < 9; i++)
        {
            if (i == 4)
            {
                continue;
            }

            var step = vec2i(i % 3 - 1, i / 3 - 1);
            var offset = vec2f(f32(step.x), f32(step.y));
            var off = dot(offset, across);
            var distance = dot(offset, offset);
            var plain = exp(-2.2f * distance);
            var along = exp(-1.6f * off * off - 0.35f * (distance - off * off));
            var weight = mix(plain, along, edge) * ub.Softness;
            var texel = textureLoad(uScene, clamp(pixel + step, vec2i(0), last), 0);
            sum += ToScreen((texel.rgb / max(texel.a, 1e-3f) + bloom) * gain) * weight;
            weights += weight;
        }

        return sum / weights;
    }

    /// <summary>From -1 to 1, most often around 0.</summary>
    private f32 Noise(u32 seed)
    {
        var first = ParticleCommon.PcgHash(seed);
        var second = ParticleCommon.PcgHash(first);
        return (f32(first >> 8) - f32(second >> 8)) / 16777216.0f;
    }

    /// <summary>Mostly the same for all colors, a little different for each.</summary>
    private vec3 Grain(ivec2 pixel)
    {
        var seed = ParticleCommon.PcgHash(u32(pixel.x) + ParticleCommon.PcgHash(u32(pixel.y) + ParticleCommon.PcgHash(ub.GrainSeed)));
        return vec3(Noise(seed)) * 0.75f + vec3(Noise(seed + 1u), Noise(seed + 2u), Noise(seed + 3u)) * 0.5f;
    }

    [FragmentShader]
    public vec4 fs_main(CompositeVaryings v)
    {
        var pixel = vec2i(floor(v.Position.xy));
        var scene = textureLoad(uScene, pixel, 0);
        var dimensions = textureDimensions(uScene);
        var size = vec2f(f32(dimensions.x), f32(dimensions.y));
        var uv = v.Position.xy / size;
        var fromMiddle = uv - 0.5f;
        // 1 in the corners.
        var outwards = dot(fromMiddle, fromMiddle) * 2.0f;
        if (ub.Fringe > 0.0f)
        {
            var shift = fromMiddle * (outwards * ub.Fringe * 1.4142f);
            var red = textureSampleLevel(uScene, uLinear, uv + shift, 0.0f).r;
            var blue = textureSampleLevel(uScene, uLinear, uv - shift, 0.0f).b;
            scene = vec4(red, scene.g, blue, scene.a);
        }

        var glow = vec3(0.0f);
        if (ub.BloomStrength > 0.0f)
        {
            var bloom = textureSampleLevel(uBloom, uLinear, uv, 0.0f);
            glow = bloom.rgb * ub.BloomStrength;
            scene = vec4(scene.rgb + glow, scene.a);
        }

        // Falls off with the square of the square, as light on a sensor does.
        var falloff = 1.0f + (inverseSqrt(1.0f - ub.Vignette) - 1.0f) * outwards;
        scene = vec4(scene.rgb * ub.WhiteBalance.xyz / (falloff * falloff), scene.a);

        var checker = (fract(v.Position.x / 20.0f) < 0.5f) != (fract(v.Position.y / 20.0f) < 0.5f);
        var checkerValue = select(0.0f, 0.25f, checker);
        var background = vec3(0.1f, 0.1f, 0.3f) * (1.0f - checkerValue) + checkerValue;

        var screen = background;
        if (scene.a > 0.0f)
        {
            var shown = ToScreen(scene.rgb / scene.a);
            if (ub.Softness > 0.0f)
            {
                shown = Softened(shown, pixel, vec2i(dimensions) - 1, glow, ub.WhiteBalance.xyz / (falloff * falloff));
            }

            if (ub.Sharpness > 0.0f)
            {
                shown = shown + Detail(pixel, vec2i(dimensions) - 1) * ub.Sharpness;
            }

            if (ub.Grain > 0.0f)
            {
                var brightness = clamp(dot(shown, vec3(0.2126f, 0.7152f, 0.0722f)), 0.0f, 1.0f);
                // Little in black, where a camera cuts the noise off, and in white, where it is lost in the light.
                shown = shown + Grain(pixel) * (ub.Grain * (0.35f + sqrt(brightness)) * (1.0f - 0.8f * brightness));
            }

            screen = mix(background, clamp(shown, vec3(0.0f), vec3(1.0f)), scene.a);
        }

        var overlay = textureLoad(uOverlay, pixel, 0);
        screen = overlay.rgb + screen * (1.0f - overlay.a);
        return new vec4(screen, 1.0f);
    }
}
