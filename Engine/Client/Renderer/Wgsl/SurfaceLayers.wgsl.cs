using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment

/// <summary>
/// Materials that are more than one smooth or rough surface: cloth, varnish, foil, hair, skin and knit. Those of
/// <see cref="PbrMaterial"/> that a material has are bits of its <c>layers</c>.
/// </summary>
[GenerateWgsl]
public static partial class SurfaceLayers
{
    /// <summary>What knit fabric covers of the skin below, from 0 to 1.</summary>
    /// <param name="stretch">How much longer than at rest the fabric is; its yarn covers that much less in both directions.</param>
    public static f32 KnitCover(f32 knit, f32 stretch, f32 NdotV)
    {
        var straight = clamp(knit / max(stretch * stretch, 0.25f), 0.0f, 0.995f);
        // Seen at an angle, a line of sight passes through more of it.
        return 1.0f - pow(1.0f - straight, 1.0f / max(NdotV, 0.12f));
    }

    /// <summary>
    /// The color that a film makes of white light, as light waves mirrored at its two sides add up or cancel out.
    /// </summary>
    /// <param name="cosine">Of the angle between the light and the film's normal.</param>
    /// <param name="thickness">In nanometres.</param>
    public static vec3 FilmColor(f32 cosine, f32 thickness)
    {
        const f32 density = 1.45f; // Refractive index.
        var inside = sqrt(1.0f - (1.0f - cosine * cosine) / (density * density));
        var detour = 2.0f * density * thickness * inside;
        // What eyes see as red, green and blue spans many wavelengths, so thick films lose their color.
        var phase = 6.28318530718f * detour / vec3(615.0f, 540.0f, 455.0f);
        var fade = exp(-pow(vec3(detour * 0.00022f), vec3(2.0f)));
        return vec3(0.5f) - vec3(0.5f) * cos(phase) * fade;
    }

    /// <summary>What a surface mirrors when seen straight on, with the film over it.</summary>
    public static vec3 Iridescent(vec3 F0, f32 iridescence, f32 cosine, f32 thickness)
    {
        // Twice, as the film's color is grey of a half on average.
        return mix(F0, min(F0 * FilmColor(cosine, thickness) * 2.0f, vec3(1.0f)), iridescence);
    }

    /// <summary>The share of light from all around that fuzz on cloth sends to the viewer; most at grazing angles.</summary>
    public static f32 SheenShare(f32 NdotV, f32 roughness)
    {
        // Rounding can push NdotV above 1, and a negative number has no power.
        var edge = max(1.0f - NdotV, 0.0f);
        return 0.04f + 0.6f * pow(edge, mix(5.0f, 2.0f, roughness));
    }

    /// <summary>What varnish mirrors: F0 is 0.04 of anything clear.</summary>
    public static f32 CoatShare(f32 clearcoat, f32 cosine)
    {
        return clearcoat * (0.04f + 0.96f * pow(clamp(1.0f - cosine, 0.0f, 1.0f), 5.0f));
    }

    /// <summary>GGX with the Smith term divided by 4 NdotL NdotV (Hammon's approximation).</summary>
    private static f32 Glint(f32 NdotH, f32 NdotL, f32 NdotV, f32 roughness)
    {
        var a = max(roughness * roughness, 0.002f);
        var a2 = a * a;
        var d = NdotH * NdotH * (a2 - 1.0f) + 1.0f;
        return a2 / max(3.14159265f * d * d, 1e-6f) * 0.5f / max(mix(2.0f * NdotL * NdotV, NdotL + NdotV, a), 1e-3f);
    }

    /// <summary>The highlight across a strand (Kajiya and Kay), which sums up to 1 over all directions across it.</summary>
    private static f32 StrandGlint(vec3 strand, vec3 H, f32 roughness)
    {
        var along = dot(strand, H);
        var exponent = clamp(2.0f / pow(max(roughness, 0.1f), 4.0f), 2.0f, 600.0f);
        return pow(max(1.0f - along * along, 0.0f), 0.5f * exponent) * sqrt(exponent) * 0.4f;
    }

    /// <summary>One lamp's light on a surface with layers, seen from V.</summary>
    /// <param name="strand">Along the hair, from the tip to its root.</param>
    /// <param name="spread">See <c>ShaderCommon.ShadeLamp</c>, also for <paramref name="dullness"/>.</param>
    /// <param name="cover">See <see cref="KnitCover"/>; 1 for what isn't knit.</param>
    /// <param name="film">Thickness of the film in nanometres.</param>
    public static vec3 Shade(PbrMaterial material, vec3 N, vec3 coatN, vec3 V, vec3 L, vec3 strand, vec3 radiance, vec3 baseColor,
        f32 metallic, f32 roughness, f32 spread, f32 dullness, f32 cover, f32 film)
    {
        var NdotV = max(dot(N, V), 1e-3f);
        var side = dot(N, L);
        var NdotL = max(side, 0.0f);
        var H = normalize(V + L);
        var VdotH = max(dot(V, H), 0.0f);
        var NdotH = max(dot(N, H), 0.0f);
        var F0 = mix(vec3(0.04f), baseColor, metallic);
        if (material.Iridescence > 0.0f)
        {
            F0 = Iridescent(F0, material.Iridescence, VdotH, film);
        }

        var F = F0 + (vec3(1.0f) - F0) * pow(clamp(1.0f - VdotH, 0.0f, 1.0f), 5.0f);
        // Light that entered skin beside a pixel leaves it there: it reaches around into the shadow, red the furthest.
        var under = material.Subsurface * mix(1.0f, 1.0f - cover, step(1e-4f, material.Knit));
        var lit = clamp((vec3(side) + under) / ((vec3(1.0f) + under) * (vec3(1.0f) + under)), vec3(0.0f), vec3(1.0f));
        var diffuse = (vec3(1.0f) - F) * (1.0f - metallic) * baseColor * lit / 3.14159265f;
        var wider = sqrt(sqrt(min(pow(roughness, 4.0f) + 0.25f * spread * spread, 1.0f)));
        var mirrored = F * Glint(NdotH, NdotL, NdotV, wider) * NdotL;
        if (material.Strands > 0.0f)
        {
            // Scales on hair tilt its surface: what it mirrors lands nearer to the root, what went through it and
            // took on its color nearer to the tip, wider.
            var around = sqrt(max(1.0f - dot(strand, L) * dot(strand, L), 0.0f));
            var facing = clamp(side * 0.75f + 0.25f, 0.0f, 1.0f);
            var surface = StrandGlint(normalize(strand - N * 0.12f), H, wider) * 0.06f;
            var through = StrandGlint(normalize(strand + N * 0.18f), H, min(wider * 1.5f, 1.0f)) * 0.35f;
            mirrored = mix(mirrored, (vec3(surface) + baseColor * through) * (facing * around), material.Strands);
            diffuse = mix(diffuse, baseColor * (0.8f * facing * around / 3.14159265f), material.Strands);
        }

        var color = diffuse + mirrored * (1.0f - dullness);
        var fuzz = material.Sheen * cover;
        var fuzziest = max(fuzz.r, max(fuzz.g, fuzz.b));
        if (fuzziest > 0.0f)
        {
            // Estevez and Kulla, "Production Friendly Microfacet Sheen BRDF".
            var inverse = 1.0f / max(material.SheenRoughness * material.SheenRoughness, 0.01f);
            var distribution = (2.0f + inverse) * pow(max(1.0f - NdotH * NdotH, 1e-4f), 0.5f * inverse) / 6.28318530718f;
            color = color * (1.0f - fuzziest * SheenShare(NdotV, material.SheenRoughness)) +
                    fuzz * (distribution * NdotL / (4.0f * (NdotL + NdotV - NdotL * NdotV)));
        }

        if (material.Clearcoat > 0.0f)
        {
            var coat = CoatShare(material.Clearcoat, VdotH);
            var coatL = max(dot(coatN, L), 0.0f);
            var coatRoughness = sqrt(sqrt(min(pow(max(material.ClearcoatRoughness, 0.04f), 4.0f) + 0.25f * spread * spread, 1.0f)));
            color = color * (1.0f - coat) + vec3(coat * (1.0f - dullness) * coatL *
                Glint(max(dot(coatN, H), 0.0f), coatL, max(dot(coatN, V), 1e-3f), coatRoughness));
        }

        return color * radiance;
    }
}
