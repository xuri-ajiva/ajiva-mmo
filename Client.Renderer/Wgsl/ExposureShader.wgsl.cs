using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Chooses the exposure for the next frame from <see cref="LuminanceHistogramShader"/>'s counts and empties them. The
/// darkest and the brightest tenth of the pixels don't count, so a lamp or the sun in view hardly matters, and black
/// pixels don't either, or a night sky would make everything under it glow.
/// </summary>
[GenerateShader]
public partial class ExposureShader
{
    public partial struct ExposureUniforms(
        f32 manual,
        f32 strength,
        // A factor, not stops.
        f32 compensation,
        f32 least,
        f32 most,
        // How much of the way to go in this frame, up and down.
        f32 brighten,
        f32 darken,
        f32 padding
    );

    /// <summary>The layout of <see cref="LuminanceHistogramShader.ExposureState"/>.</summary>
    public partial struct ExposureState(
        f32 exposure,
        // The average of the picture without exposure.
        f32 luminance,
        f32 target,
        f32 padding
    );

    public partial struct Histogram(
        u32[] bins
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private ExposureUniforms ub;

    [Group(0), BindingMode(BindingType.Storage)]
    private Histogram histogram;

    public partial struct StateBuffer(
        ExposureState[] items
    );

    [Group(0), BindingMode(BindingType.Storage)]
    private StateBuffer state;

    [ComputeShader]
    [WorkgroupSize(1)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var total = 0u;
        for (var i = 1u; i < 256u; i++)
        {
            total += histogram.Bins[i];
        }

        var skip = f32(total) * 0.1f;
        var take = f32(total) * 0.8f;
        var taken = 0.0f;
        var sum = 0.0f;
        for (var i = 0u; i < 256u; i++)
        {
            if (i > 0u)
            {
                var count = f32(histogram.Bins[i]);
                var skipped = min(skip, count);
                skip -= skipped;
                var used = min(count - skipped, take - taken);
                taken += used;
                sum += used * ((f32(i) + 0.5f) / 8.0f - 16.0f);
            }

            histogram.Bins[i] = 0u;
        }

        // With nothing but black in view there is nothing to adjust to.
        if (taken > 0.0f)
        {
            const f32 middleGrey = 0.18f;
            var luminance = exp2(sum / taken);
            var wanted = ub.Manual * pow(middleGrey / (luminance * ub.Manual), ub.Strength) * ub.Compensation;
            wanted = clamp(wanted, ub.Least, ub.Most);
            var before = state.Items[0].Exposure;
            // In stops, because that is how brightness is seen.
            var share = select(ub.Darken, ub.Brighten, wanted > before);
            state.Items[0].Exposure = before * pow(wanted / before, share);
            state.Items[0].Luminance = luminance;
            state.Items[0].Target = wanted;
        }
    }
}
