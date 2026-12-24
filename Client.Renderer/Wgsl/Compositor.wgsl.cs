using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Adds the bloom to the exposed scene, tone maps it, encodes sRGB for the screen, and then blends it over a checkerboard, which
/// shows where there is no sky, and puts the overlay on top; the colors of both are already meant for the screen.
/// </summary>
/// <remarks>
/// Scene and bloom are premultiplied by coverage, see <see cref="SceneMergeShader"/>, so silhouettes against the
/// checkerboard stay smooth.
/// </remarks>
[GenerateShader]
public partial class CompositorShader
{
    public partial struct CompositeVaryings(
        [Builtin("position")] vec4 position
    );

    public partial struct Uniforms(
        u32 toneMapper,
        f32 bloomStrength,
        // See Client.Renderer.ColorGrading; both 1 for none.
        f32 contrast,
        f32 saturation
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
        if (ub.ToneMapper == 1u) // Client.Renderer.ToneMapper.PbrNeutral
        {
            mapped = PbrNeutral(exposed);
        }
        else if (ub.ToneMapper == 2u) // Client.Renderer.ToneMapper.AgX
        {
            mapped = AgX(exposed);
        }
        else
        {
            mapped = exposed;
        }

        var screen = vec3(SrgbEncode(mapped.r), SrgbEncode(mapped.g), SrgbEncode(mapped.b));
        if (ub.Contrast != 1.0f || ub.Saturation != 1.0f)
        {
            screen = pow(screen, vec3(max(ub.Contrast, 0.01f)));
            var gray = dot(screen, vec3(0.2126f, 0.7152f, 0.0722f));
            screen = clamp(gray + (screen - gray) * ub.Saturation, vec3(0.0f), vec3(1.0f));
        }

        return screen;
    }

    [FragmentShader]
    public vec4 fs_main(CompositeVaryings v)
    {
        var pixel = vec2i(floor(v.Position.xy));
        var scene = textureLoad(uScene, pixel, 0);
        if (ub.BloomStrength > 0.0f)
        {
            var size = textureDimensions(uScene);
            var bloom = textureSampleLevel(uBloom, uLinear, v.Position.xy / vec2f(f32(size.x), f32(size.y)), 0.0f);
            scene = vec4(scene.rgb + bloom.rgb * ub.BloomStrength, scene.a);
        }

        var checker = (fract(v.Position.x / 20.0f) < 0.5f) != (fract(v.Position.y / 20.0f) < 0.5f);
        var checkerValue = select(0.0f, 0.25f, checker);
        var background = vec3(0.1f, 0.1f, 0.3f) * (1.0f - checkerValue) + checkerValue;

        var screen = background;
        if (scene.a > 0.0f)
        {
            screen = mix(background, ToScreen(scene.rgb / scene.a), scene.a);
        }

        var overlay = textureLoad(uOverlay, pixel, 0);
        screen = overlay.rgb + screen * (1.0f - overlay.a);
        return new vec4(screen, 1.0f);
    }
}
