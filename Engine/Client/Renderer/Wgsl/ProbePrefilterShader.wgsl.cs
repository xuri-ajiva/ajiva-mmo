using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Prefilters one roughness mip level of a captured probe cubemap using GGX importance sampling (same split-sum
/// kernel as <see cref="SkyReflectionShader"/>), writing all 6 faces into a slice of the probe cube array.
/// </summary>
[GenerateShader]
[WgslImport(typeof(ProbePrefilterUniform))]
[WgslImport(typeof(ShaderCommon))]
public partial class ProbePrefilterShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ProbePrefilterUniform ubPrefilter;

    [Group(0)] private readonly texture_cube<f32> uSource = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    [Group(0)] private readonly texture_storage_2d_array<rgba16float, write> uTarget = null!;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        const f32 pi = 3.14159265359f;
        const u32 count = 64u;
        var size = textureDimensions(uTarget);
        if (id.x < size.x && id.y < size.y)
        {
            var normal = normalize(ShaderCommon.DirectionOf(id, f32(size.x)));
            var roughness = ubPrefilter.Roughness;
            var sharpLevel = ubPrefilter.SharpLevel;
            var sourceSize = ubPrefilter.SourceSize;
            var light = textureSampleLevel(uSource, uSampler, normal, sharpLevel).rgb;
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
                    var x = (f32(i) + 0.5f) / f32(count);
                    var y = f32(reverseBits(i)) / 4294967296.0f;
                    var cosine = sqrt((1.0f - x) / (1.0f + (a * a - 1.0f) * x));
                    var sine = sqrt(max(1.0f - cosine * cosine, 0.0f));
                    var half = tangent * (sine * cos(2.0f * pi * y)) + bitangent * (sine * sin(2.0f * pi * y)) + normal * cosine;
                    var toLight = 2.0f * cosine * half - normal;
                    var weight = dot(normal, toLight);
                    if (weight > 0.0f)
                    {
                        var denominator = cosine * cosine * (a * a - 1.0f) + 1.0f;
                        var probability = a * a / (pi * denominator * denominator) * 0.25f;
                        var sampleAngle = 1.0f / (f32(count) * probability);
                        var texelAngle = 4.0f * pi / (6.0f * sourceSize * sourceSize);
                        var level = max(0.5f * log2(sampleAngle / texelAngle) + 1.0f, sharpLevel);
                        sum += textureSampleLevel(uSource, uSampler, toLight, level).rgb * weight;
                        weights += weight;
                    }
                }

                light = sum / max(weights, 1e-4f);
            }

            textureStore(uTarget, id.xy, id.z, vec4(light, 1.0f));
        }
    }
}
