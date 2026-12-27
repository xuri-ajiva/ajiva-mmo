using Engine.Client.Renderer.Wgsl;
using Engine.Generators;
using GlmSharp;

namespace Tests.Client.Renderer;

using static Engine.Client.Renderer.Wgsl.BuiltIn;

#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Calls the functions that light a surface with random values and the awkward ones between them: vectors that are the
/// same, opposite or at a right angle, and pixels that cover nothing or half the world. See <see cref="SurfaceMathTests"/>.
/// </summary>
[GenerateShader]
[WgslImport(typeof(PbrMaterial))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(SurfaceLayers))]
[WgslImport(typeof(PatternedSurface))]
[WgslImport(typeof(SurfacePatterns))]
public partial class SurfaceMathShader
{
    public partial struct ResultBuffer(
        // Of the function with that index: an invocation that got a value that is no number or infinite, plus 1.
        u32[] broken
    );

    [Group(0), BindingMode(BindingType.Storage)]
    private ResultBuffer result;

    private static f32 Random(u32 seed)
    {
        // Jarzynski and Olano, "Hash Functions for GPU Rendering" (pcg).
        var state = seed * 747796405u + 2891336453u;
        var word = ((state >> (i32)((state >> 28) + 4u)) ^ state) * 277803737u;
        return f32(((word >> 22) ^ word) >> 8) / 16777216.0f;
    }

    /// <summary>From 0 to 1, often exactly one of them.</summary>
    private static f32 Share(u32 seed)
    {
        return clamp(Random(seed) * 1.6f - 0.3f, 0.0f, 1.0f);
    }

    /// <summary>A direction, often the same as another, nearly so, or nearly at a right angle to it.</summary>
    private static vec3 Direction(u32 seed, vec3 other)
    {
        var random = normalize(vec3(Random(seed), Random(seed + 1u), Random(seed + 2u)) * 2.0f - 0.999f);
        var kind = u32(Random(seed + 3u) * 8.0f);
        if (kind == 0u)
        {
            return other;
        }

        if (kind == 1u)
        {
            return normalize(other + random * exp2(-24.0f * Random(seed + 4u)));
        }

        if (kind == 2u)
        {
            return normalize(random - other * (dot(random, other) + 0.0001f * Random(seed + 5u)));
        }

        return random;
    }

    private static bool IsFinite(vec3 value)
    {
        // Compilers may take it for granted that a value equals itself.
        return (bitcast<u32>(abs(value.x) + abs(value.y) + abs(value.z)) & 2139095040u) != 2139095040u;
    }

    private void Check(u32 function, u32 invocation, vec3 value)
    {
        if (!IsFinite(value))
        {
            result.Broken[function] = invocation + 1u;
        }
    }

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var invocation = id.y * 65536u + id.x;
        var seed = invocation * 128u;
        var N = Direction(seed + 0u, vec3(0.0f, 1.0f, 0.0f));
        var V = Direction(seed + 8u, N);
        var L = Direction(seed + 16u, V);
        var coatN = Direction(seed + 24u, N);
        var strand = Direction(seed + 32u, N);
        var baseColor = vec3(Share(seed + 40u), Share(seed + 41u), Share(seed + 42u));
        var metallic = Share(seed + 43u);
        var roughness = max(Share(seed + 44u), 0.04f);
        var spread = Share(seed + 45u) * 2.0f;
        var dullness = Share(seed + 46u);

        var material = new PbrMaterial();
        material.Clearcoat = Share(seed + 47u);
        material.ClearcoatRoughness = Share(seed + 48u);
        material.Iridescence = Share(seed + 49u);
        material.Sheen = vec3(Share(seed + 50u), Share(seed + 51u), Share(seed + 52u));
        material.SheenRoughness = Share(seed + 53u);
        material.Subsurface = vec3(Share(seed + 54u), Share(seed + 55u), Share(seed + 56u));
        material.Strands = Share(seed + 57u);
        material.Knit = Share(seed + 58u);
        var film = Share(seed + 59u) * 1200.0f;
        var cover = SurfaceLayers.KnitCover(material.Knit, Share(seed + 60u) * 3.0f, clamp(dot(N, V), 0.0f, 1.0f));
        Check(0u, invocation, vec3(cover));
        Check(1u, invocation, SurfaceLayers.Shade(material, N, coatN, V, L, strand, vec3(1.0f), baseColor, metallic, roughness,
            spread, dullness, cover, film));
        Check(2u, invocation, ShaderCommon.ShadeLamp(N, V, L, vec3(1.0f), baseColor, metallic, roughness, spread, dullness));
        Check(3u, invocation, ShaderCommon.Retroreflect(N, V, L, vec3(1.0f), baseColor, 1.0f));

        // Mostly within a level, sometimes as far away as where a ray along a surface seems to meet it.
        var far = select(100.0f, 1e12f, Random(seed + 61u) < 0.1f);
        var position = (vec3(Random(seed + 62u), Random(seed + 63u), Random(seed + 64u)) * 2.0f - 1.0f) * far * Share(seed + 65u);
        var size = select(exp2(40.0f * Random(seed + 66u) - 24.0f), 0.0f, Random(seed + 67u) < 0.1f);
        var right = Direction(seed + 68u, V) * size;
        var below = Direction(seed + 76u, right) * size;
        var pattern = 1u + invocation % 6u;
        var surface = SurfacePatterns.PatternAt(pattern, exp2(8.0f * Random(seed + 84u) - 4.0f), Share(seed + 85u), position, N, right, below,
            V * Share(seed + 86u) * 100.0f, false);
        Check(3u + pattern, invocation, surface.Color);
        Check(9u + pattern, invocation, surface.Normal + surface.Roughness);
        // The third corner is often on the line through the other two as seen from the camera.
        var c0 = vec4(right, 1.0f);
        var c1 = vec4(below, 1.0f) + vec4(N, 0.0f) * Random(seed + 100u);
        var c2 = mix(c0, c1, Random(seed + 101u) * 3.0f - 1.0f) + vec4(V, 1.0f) * (Share(seed + 102u) * exp2(-30.0f * Random(seed + 103u)));
        var ndc = mix(c0, c1, Random(seed + 104u)).xy;
        var weights = ShaderCommon.EdgeWeights(c0, c1, c2, ndc);
        var shares = ShaderCommon.CornerShares(weights);
        Check(17u, invocation, shares);
        Check(17u, invocation, ShaderCommon.CornerSharesChange(weights, ShaderCommon.EdgeWeights(c0, c1, c2, ndc + vec2(0.001f, 0.0f))));
        if (min(shares.x, min(shares.y, shares.z)) < 0.0f || abs(shares.x + shares.y + shares.z - 1.0f) > 1e-5f)
        {
            result.Broken[17] = invocation + 1u;
        }

        var noNumber = bitcast<f32>(2139095041u + (invocation & 1023u));
        Check(18u, invocation, ShaderCommon.StorableLight(vec3(1.0f, noNumber, 2.0f)));
        // This one has to break, or the check is worth nothing.
        Check(16u, invocation, vec3(noNumber));
    }
}
