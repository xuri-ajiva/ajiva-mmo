using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Blurs the sky as surfaces of one roughness reflect it, into one level of a cube map: the first half of the split sum
/// (Karis, "Real Shading in Unreal Engine 4", 2013). The roughness follows from the level's size.
/// </summary>
/// <remarks>
/// Samples stand for larger parts of the sky the less likely they are, and read it at a level of that size (Colbert and
/// Krivanek, "GPU-Based Importance Sampling", 2007), so few are enough.
/// </remarks>
[GenerateShader]
public partial class SkyReflectionShader
{
    [Group(0)] private readonly texture_cube<f32> uSky = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    [Group(0)] private readonly texture_storage_2d_array<rgba16float, write> uLevel = null!;

    /// <summary>The direction through the middle of a texel of a cube map's face, not normalized.</summary>
    private static vec3 DirectionOf(uvec3 texel, f32 size)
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

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        const f32 pi = 3.14159265359f;
        const f32 sharpestSize = 128.0f; // SkyPipeline.ReflectionSize
        const f32 lastLevel = 5.0f; // SkyPipeline.ReflectionLevels - 1
        const f32 skySize = 512.0f; // SkyPipeline.SkySize
        const u32 count = 64u;
        var size = textureDimensions(uLevel);
        if (id.x < size.x && id.y < size.y)
        {
            var normal = normalize(DirectionOf(id, f32(size.x)));
            var roughness = log2(sharpestSize / f32(size.x)) / lastLevel;
            var sharpLevel = log2(skySize / sharpestSize);
            var light = textureSampleLevel(uSky, uSampler, normal, sharpLevel).rgb;
            if (roughness > 0.0f)
            {
                var a = roughness * roughness;
                var side = vec3(1.0f, 0.0f, 0.0f);
                if (abs(normal.x) > 0.7f)
                {
                    side = vec3(0.0f, 1.0f, 0.0f);
                }

                var tangent = normalize(cross(side, normal));
                var bitangent = cross(normal, tangent);
                var sum = vec3(0.0f);
                var weights = 0.0f;
                for (var i = 0u; i < count; i++)
                {
                    // Hammersley points, spread like the GGX distribution of normals.
                    var x = (f32(i) + 0.5f) / f32(count);
                    var y = f32(reverseBits(i)) / 4294967296.0f;
                    var cosine = sqrt((1.0f - x) / (1.0f + (a * a - 1.0f) * x));
                    var sine = sqrt(max(1.0f - cosine * cosine, 0.0f));
                    var half = tangent * (sine * cos(2.0f * pi * y)) + bitangent * (sine * sin(2.0f * pi * y)) + normal * cosine;
                    // Seen straight on, as the view direction isn't known here.
                    var toLight = 2.0f * cosine * half - normal;
                    var weight = dot(normal, toLight);
                    if (weight > 0.0f)
                    {
                        var denominator = cosine * cosine * (a * a - 1.0f) + 1.0f;
                        var probability = a * a / (pi * denominator * denominator) * 0.25f;
                        var sampleAngle = 1.0f / (f32(count) * probability);
                        var texelAngle = 4.0f * pi / (6.0f * skySize * skySize);
                        var level = max(0.5f * log2(sampleAngle / texelAngle) + 1.0f, sharpLevel);
                        sum += textureSampleLevel(uSky, uSampler, toLight, level).rgb * weight;
                        weights += weight;
                    }
                }

                light = sum / max(weights, 1e-4f);
            }

            textureStore(uLevel, id.xy, id.z, vec4(light, 1.0f));
        }
    }
}
