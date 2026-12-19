using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Puts the transparent layer over the lit scene in linear light, tone maps it, encodes sRGB for the screen, and then
/// blends it over the background and puts the overlay on top, whose colors are already meant for the screen. The sky is
/// part of the scene's light; without it the background is a checkerboard in screen colors.
/// </summary>
/// <remarks>
/// The lit scene is premultiplied: its alpha is how much of the pixel geometry covers (0 or 1 for deferred, the
/// resolved sample coverage for multisampled Forward+), so silhouettes against the background stay smooth.
/// </remarks>
[GenerateShader]
public partial class CompositorShader
{
    public partial struct CompositeVaryings(
        [Builtin("position")] vec4 position,
        [Location(0)] vec2 texCoord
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
        // 1 puts the sky behind the scene, 0 a checkerboard.
        u32 skyEnabled,
        f32 exposure,
        u32 toneMapper,
        u32 padding1,
        u32 padding2
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    public Uniforms ub;

    [Group(0)] private readonly texture_2d<f32> uColor = null!;
    [Group(0)] private readonly texture_2d<f32> uAccum = null!;
    [Group(0)] private readonly texture_2d<f32> uRevea = null!;
    [Group(0)] private readonly texture_2d<f32> uOverlay = null!;
    [Group(0)] private readonly texture_cube<f32> uSky = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uSkySampler = null!;

    [VertexShader]
    public CompositeVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        // Generate a fullscreen triangle (outputs vertices (-1,-1), (3,-1), (-1, 3))
        // UVs will be (0,0), (2,0), (0,2) respectively.
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        var pos = vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f);

        return new CompositeVaryings(pos, uv);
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

    private vec3 ToScreen(vec3 linear)
    {
        var exposed = linear * ub.Exposure;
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

        return vec3(SrgbEncode(mapped.r), SrgbEncode(mapped.g), SrgbEncode(mapped.b));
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
    public vec4 fs_main(CompositeVaryings v)
    {
        var uv = vec2i(floor(v.Position.xy));
        var color = textureLoad(uColor, uv, 0);
        var accum = textureLoad(uAccum, uv, 0);
        var reveal = textureLoad(uRevea, uv, 0);

        // Weighted blended OIT: the average transparent color, Sum(C*A*W) / Sum(A*W), covering 1 - Product(1 - A).
        var avgTransparentColor = accum.rgb / max(accum.a, 1e-5f);
        var totalOpacity = 1.0f - reveal.r;

        // Transparent over opaque, both premultiplied; coverage is what of the pixel either covers.
        var lit = avgTransparentColor * totalOpacity + color.rgb * (1.0f - totalOpacity);
        var coverage = totalOpacity + color.a * (1.0f - totalOpacity);

        var sky = Sky(v.TexCoord * 2.0f - 1.0f);
        if (ub.SkyEnabled != 0u)
        {
            lit += sky * (1.0f - coverage);
            coverage = 1.0f;
        }

        var checker = (fract(v.Position.x / 20.0f) < 0.5f) != (fract(v.Position.y / 20.0f) < 0.5f);
        var checkerValue = select(0.0f, 0.25f, checker);
        var background = vec3(0.1f, 0.1f, 0.3f) * (1.0f - checkerValue) + checkerValue;

        var screen = background;
        if (coverage > 0.0f)
        {
            screen = mix(background, ToScreen(lit / coverage), coverage);
        }

        var overlay = textureLoad(uOverlay, uv, 0);
        screen = overlay.rgb + screen * (1.0f - overlay.a);
        return new vec4(screen, 1.0f);
    }
}
