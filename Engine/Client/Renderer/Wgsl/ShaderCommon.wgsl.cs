using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment

/// <summary>
/// Shared struct-free WGSL helpers imported across PBR, sky, culling, fog, and visibility shaders.
/// </summary>
[GenerateWgsl]
public static partial class ShaderCommon
{
    public static bool HasTexture(u32 flags, u32 textureBit)
    {
        return (flags & textureBit) != 0u;
    }

    public static vec2 UvFor(u32 flags, u32 textureBit, vec2 uv0, vec2 uv1)
    {
        if ((flags & (textureBit * 256u)) != 0u)
        {
            return uv1;
        }

        return uv0;
    }

    public static f32 DistributionGGX(f32 NdotH, f32 roughness)
    {
        var a = roughness * roughness;
        var a2 = a * a;
        var denom = NdotH * NdotH * (a2 - 1.0f) + 1.0f;
        return a2 / max(3.14159265359f * denom * denom, 1e-5f);
    }

    public static f32 GeometrySchlickGGX(f32 NdotX, f32 roughness)
    {
        var r = roughness + 1.0f;
        var k = r * r / 8.0f;
        return NdotX / max(NdotX * (1.0f - k) + k, 1e-5f);
    }

    public static vec3 FresnelSchlick(f32 cosTheta, vec3 F0)
    {
        return F0 + (vec3(1.0f) - F0) * pow(clamp(1.0f - cosTheta, 0.0f, 1.0f), 5.0f);
    }

    /// <summary>
    /// The share of light from all around that GGX reflects to the viewer: F0 times x plus y (Karis, "Physically Based
    /// Shading on Mobile", 2014).
    /// </summary>
    public static vec2 ReflectedShare(f32 NdotV, f32 roughness)
    {
        var r = roughness * vec4(-1.0f, -0.0275f, -0.572f, 0.022f) + vec4(1.0f, 0.0425f, 1.04f, -0.04f);
        var a = min(r.x * r.x, exp2(-9.28f * NdotV)) * r.x + r.y;
        return vec2(-1.04f * a + r.z, 1.04f * a + r.w);
    }

    /// <summary>
    /// How much of the sky a reflection sees where <paramref name="visibility"/> of it lights the surface: smooth
    /// surfaces look past nearby occluders (Lagarde and de Rousiers, "Moving Frostbite to Physically Based Rendering",
    /// 2014).
    /// </summary>
    public static f32 ReflectionVisibility(f32 NdotV, f32 visibility, f32 roughness)
    {
        return clamp(pow(NdotV + visibility, exp2(-16.0f * roughness - 1.0f)) - 1.0f + visibility, 0.0f, 1.0f);
    }

    /// <summary>Cook-Torrance GGX specular plus energy-conserving Lambert diffuse, for one light.</summary>
    public static vec3 ShadePbr(vec3 N, vec3 V, vec3 L, vec3 radiance, vec3 baseColor, f32 metallic, f32 roughness)
    {
        return ShadeLamp(N, V, L, radiance, baseColor, metallic, roughness, 0.0f, 0.0f);
    }

    /// <summary><see cref="ShadePbr"/> for a light that is no point.</summary>
    /// <param name="spread">
    /// The light's size divided by its distance. Its highlight gets that much wider and dimmer, like the picture of a
    /// disc in a mirror (Karis, "Real Shading in Unreal Engine 4", 2013).
    /// </param>
    /// <param name="dullness">How much of the highlight is left out.</param>
    public static vec3 ShadeLamp(vec3 N, vec3 V, vec3 L, vec3 radiance, vec3 baseColor, f32 metallic, f32 roughness,
        f32 spread, f32 dullness)
    {
        var NdotL = max(dot(N, L), 0.0f);
        if (NdotL <= 0.0f)
        {
            return vec3(0.0f);
        }

        var H = normalize(V + L);
        var NdotV = max(dot(N, V), 0.0f);
        var F = FresnelSchlick(max(dot(V, H), 0.0f), mix(vec3(0.04f), baseColor, metallic));
        var D = DistributionGGX(max(dot(N, H), 0.0f), sqrt(min(roughness * roughness + 0.5f * spread, 1.0f)));
        var G = GeometrySchlickGGX(NdotV, roughness) * GeometrySchlickGGX(NdotL, roughness);
        var specular = D * G * F / (4.0f * NdotV * NdotL + 1e-5f);
        var kD = (vec3(1.0f) - F) * (1.0f - metallic);
        return (kD * baseColor / 3.14159265359f + specular * (1.0f - dullness)) * radiance * NdotL;
    }

    /// <summary>What of a light goes in a direction.</summary>
    /// <param name="cone">
    /// For spot lights, their direction divided by how much the cosine falls from their inner to their outer angle, and in
    /// w what makes the share 0 at the outer one. Zero for all others.
    /// </param>
    /// <param name="toLight">Of length 1.</param>
    public static f32 ConeShare(vec4 cone, vec3 toLight)
    {
        var share = clamp(1.0f + cone.w - dot(cone.xyz, toLight), 0.0f, 1.0f);
        return share * share;
    }

    /// <summary>What reflective sheeting sends back towards the light, spread around it by about 2 degrees.</summary>
    /// <param name="share">Of the light that arrives.</param>
    public static vec3 Retroreflect(vec3 N, vec3 V, vec3 L, vec3 radiance, vec3 baseColor, f32 share)
    {
        const f32 spread = 0.04f; // In radians.
        const f32 peak = 99.47f; // 1 / (2 pi spread^2), so that no more comes back than arrived.
        // 1 - cos is half the squared angle, but too coarse in floats for angles this small.
        var apart = V - L;
        return baseColor * radiance * (share * peak * exp(-0.5f * dot(apart, apart) / (spread * spread)) * max(dot(N, L), 0.0f));
    }

    /// <summary>
    /// Geometric specular anti-aliasing (Tokuyoshi and Kaplanyan, in Filament's form): where the normal turns quickly
    /// across a pixel, widen the highlight so it covers the pixel instead of sparkling between frames.
    /// </summary>
    public static f32 FilterRoughness(f32 perceptualRoughness, f32 normalVariance)
    {
        const f32 strength = 0.15f;
        const f32 limit = 0.2f;
        var roughness = perceptualRoughness * perceptualRoughness;
        var kernel = min(2.0f * strength * normalVariance, limit);
        return sqrt(sqrt(clamp(roughness * roughness + kernel, 0.0f, 1.0f)));
    }

    /// <summary>
    /// An angle that looks random from pixel to pixel, to turn sample patterns by: interleaved gradient noise (Jimenez,
    /// "Next Generation Post Processing in Call of Duty: Advanced Warfare").
    /// </summary>
    public static f32 NoiseAngle(vec2 pixel)
    {
        return 6.28318530718f * fract(52.9829189f * fract(dot(pixel, vec2(0.06711056f, 0.00583715f))));
    }

    /// <summary>
    /// Flat cluster index for a screen position (top-left UV in [0, 1]) and positive view-space depth.
    /// </summary>
    public static u32 ClusterIndex(vec2 screenUv, f32 viewDepth, uvec3 counts, f32 sliceNear, f32 sliceFar)
    {
        // Fragment/UV y grows downwards; cluster tiles count from the bottom like NDC.
        var tile = vec2u(clamp(
            vec2(screenUv.x, 1.0f - screenUv.y) * vec2(f32(counts.x), f32(counts.y)),
            vec2(0.0f), vec2(f32(counts.x - 1u), f32(counts.y - 1u))));
        var slices = f32(counts.z);
        var slice = u32(clamp(floor(log2(max(viewDepth, 1e-4f) / sliceNear) /
                                    log2(sliceFar / sliceNear) * slices), 0.0f, slices - 1.0f));
        return (slice * counts.y + tile.y) * counts.x + tile.x;
    }

    /// <summary>The direction through the middle of a texel of a cube map's face, not normalized.</summary>
    public static vec3 DirectionOf(uvec3 texel, f32 size)
    {
        var u = (f32(texel.x) + 0.5f) / size * 2.0f - 1.0f;
        var v = (f32(texel.y) + 0.5f) / size * 2.0f - 1.0f;
        if (texel.z == 0u)
        {
            return vec3(1.0f, -v, -u);
        }

        if (texel.z == 1u)
        {
            return vec3(-1.0f, -v, u);
        }

        if (texel.z == 2u)
        {
            return vec3(u, 1.0f, v);
        }

        if (texel.z == 3u)
        {
            return vec3(u, -1.0f, -v);
        }

        if (texel.z == 4u)
        {
            return vec3(u, -v, 1.0f);
        }

        return vec3(-u, -v, -1.0f);
    }

    /// <summary>The centre (xyz) and radius (w) of an object-space sphere in the world, at its largest scale.</summary>
    public static vec4 WorldSphere(mat4 transform, vec3 center, f32 radius)
    {
        var scaleX = length(vec4(transform[0]).xyz);
        var scaleY = length(vec4(transform[1]).xyz);
        var scaleZ = length(vec4(transform[2]).xyz);
        return vec4((transform * vec4(center, 1.0f)).xyz, radius * max(max(scaleX, scaleY), scaleZ));
    }

    /// <summary>
    /// The weights of a triangle's corners where a pixel looks through it, perspective-correct: those that combine the
    /// corners' clip positions into a point on the ray through <paramref name="ndc"/>. Also right for corners behind
    /// the camera (Olano and Greer, "Triangle Scan Conversion using 2D Homogeneous Coordinates"). Not yet divided by
    /// their sum, whose sign tells the side.
    /// </summary>
    public static vec3 EdgeWeights(vec4 c0, vec4 c1, vec4 c2, vec2 ndc)
    {
        // Relative to the pixel, so small triangles keep their precision.
        var a = c0.xy - ndc * c0.w;
        var b = c1.xy - ndc * c1.w;
        var c = c2.xy - ndc * c2.w;
        return vec3(b.x * c.y - b.y * c.x, c.x * a.y - c.y * a.x, a.x * b.y - a.y * b.x);
    }

    /// <summary>
    /// The shares of a triangle's corners in the point that <see cref="EdgeWeights"/> are for, or in one nearby on the
    /// triangle if that isn't on it. Seen from its side a triangle has no area, so all weights can be 0 where it still
    /// covers a sample.
    /// </summary>
    public static vec3 CornerShares(vec3 edgeWeights)
    {
        var inside = max(edgeWeights * sign(edgeWeights.x + edgeWeights.y + edgeWeights.z), vec3(0.0f)) + 1e-30f;
        return inside / (inside.x + inside.y + inside.z);
    }

    /// <summary>
    /// How much the shares of the corners change from one point to another, also outside of the triangle; limited, as
    /// they change without end where one looks along it.
    /// </summary>
    public static vec3 CornerSharesChange(vec3 edgeWeights, vec3 otherEdgeWeights)
    {
        const f32 most = 1000.0f;
        const f32 least = 1e-30f;
        var sum = edgeWeights.x + edgeWeights.y + edgeWeights.z;
        var otherSum = otherEdgeWeights.x + otherEdgeWeights.y + otherEdgeWeights.z;
        return clamp(otherEdgeWeights / select(otherSum, least, abs(otherSum) < least) -
                     edgeWeights / select(sum, least, abs(sum) < least), vec3(-most), vec3(most));
    }

    /// <summary>
    /// Lit color as it may go into the scene's half floats, which light the next frames too: what is no number or
    /// infinite would spread over the whole screen there. It turns magenta instead, so that a mistake in a material
    /// shows where it is.
    /// </summary>
    public static vec3 StorableLight(vec3 light)
    {
        const u32 exponent = 2139095040u;
        // Compilers take it for granted that a value equals itself, so only its bits tell.
        if ((bitcast<u32>(abs(light.x) + abs(light.y) + abs(light.z)) & exponent) == exponent)
        {
            return vec3(1.0f, 0.0f, 1.0f);
        }

        return min(light, vec3(60000.0f));
    }

    public static vec2 Blend2(vec2 a, vec2 b, vec2 c, vec3 weights)
    {
        return a * weights.x + b * weights.y + c * weights.z;
    }

    public static vec3 Blend3(vec3 a, vec3 b, vec3 c, vec3 weights)
    {
        return a * weights.x + b * weights.y + c * weights.z;
    }
}
