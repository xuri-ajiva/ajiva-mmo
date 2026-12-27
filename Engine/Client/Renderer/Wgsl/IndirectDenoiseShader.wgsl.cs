using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Brings the half-resolution light of <see cref="IndirectAccumulateShader"/> to full resolution and averages 4x4 of its
/// texels, the size of the noise pattern, so every slice angle of the pattern ends up in each pixel. Each texel
/// stands for the top-left pixel of its 2x2 block, and pixels between two texels get a mix of their averages. Texels count less the further that pixel's depth and normal are
/// from this pixel's, so occlusion doesn't bleed across edges. The strengths are applied after the average.
/// </summary>
[GenerateShader]
public partial class IndirectDenoiseShader
{
    public partial struct DenoiseUniforms(
        mat4 inverseProjection,
        f32 aoStrength,
        f32 indirectStrength,
        u32 padding0,
        u32 padding1
    );

    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private DenoiseUniforms ub;

    // Half resolution.
    [Group(0)] private readonly texture_2d<f32> uLight = null!;
    [Group(0)] private readonly texture_depth_2d uDepth = null!;
    [Group(0)] private readonly texture_2d<f32> uWorldNormal = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    /// <summary>Distance from the camera plane; for a perspective projection it depends on the depth alone.</summary>
    private f32 ViewDepth(f32 depth)
    {
        var position = ub.InverseProjection * vec4(0.0f, 0.0f, depth, 1.0f);
        return abs(position.z / position.w);
    }

    /// <summary>WGSL's pow is undefined at 0, so the visibility stays just above it.</summary>
    private vec4 ApplyStrength(vec4 result)
    {
        return vec4(result.rgb * ub.IndirectStrength, pow(max(result.a, 1e-4f), ub.AoStrength));
    }

    [FragmentShader]
    public vec4 fs_main(FullscreenVaryings v)
    {
        var coord = vec2i(floor(v.Position.xy));
        var depth = textureLoad(uDepth, coord, 0);
        if (depth <= 0.0f)
        {
            return vec4(0.0f, 0.0f, 0.0f, 1.0f);
        }

        var size = vec2i(textureDimensions(uDepth));
        var halfSize = (size + 1) / 2;
        var centreTexel = coord / 2;
        // How far the pixel is from that texel's, in texels.
        var between = vec2f(f32(coord.x & 1), f32(coord.y & 1)) * 0.5f;
        var centreDepth = ViewDepth(depth);
        var centreNormal = textureLoad(uWorldNormal, coord, 0).xyz * 2.0f - 1.0f;

        var sum = vec4(0.0f);
        var totalWeight = 0.0f;
        for (var y = -2; y <= 2; y++)
        {
            for (var x = -2; x <= 2; x++)
            {
                // The average of 4 texels mixed linearly with that of the next 4.
                var offset = abs(vec2f(f32(x), f32(y)) - between);
                var share = clamp(vec2(2.5f) - offset, vec2(0.0f), vec2(1.0f));
                if (share.x * share.y <= 0.0f)
                {
                    continue;
                }

                var texel = clamp(centreTexel + vec2i(x, y), vec2i(0), halfSize - 1);
                var neighbour = min(texel * 2, size - 1);
                var neighbourDepth = textureLoad(uDepth, neighbour, 0);
                if (neighbourDepth <= 0.0f)
                {
                    continue;
                }

                var normal = textureLoad(uWorldNormal, neighbour, 0).xyz * 2.0f - 1.0f;
                var depthWeight =
                    max(0.0f, 1.0f - abs(ViewDepth(neighbourDepth) - centreDepth) / (0.05f * centreDepth));
                var normalWeight = pow(clamp(dot(normal, centreNormal), 0.0f, 1.0f), 8.0f);
                var weight = depthWeight * normalWeight * share.x * share.y;
                sum += textureLoad(uLight, texel, 0) * weight;
                totalWeight += weight;
            }
        }

        var result = textureLoad(uLight, min(centreTexel, halfSize - 1), 0);
        if (totalWeight > 1e-4f)
        {
            result = sum / totalWeight;
        }

        return ApplyStrength(result);
    }
}
