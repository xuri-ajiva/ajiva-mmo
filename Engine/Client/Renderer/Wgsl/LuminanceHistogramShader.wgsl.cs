using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Counts how many pixels are how bright, for <see cref="ExposureShader"/>: 8 bins per doubling from 2^-16 on. One pixel
/// of four is enough. Bin 0 takes what is black or empty.
/// </summary>
/// <remarks>
/// A pixel counts 256 times, split between the two bins whose middles are nearest. In one bin only, a large even wall at
/// the border of two would change the exposure back and forth.
/// </remarks>
[GenerateShader]
[WgslImport(typeof(ExposureState))]
public partial class LuminanceHistogramShader
{
    public partial struct Histogram(
        atomic<u32>[] bins
    );

    /// <summary>The merged scene, with <see cref="ub"/>'s exposure already applied.</summary>
    [Group(0)] private readonly texture_2d<f32> uScene = null!;

    [Group(0), BindingMode(BindingType.Uniform)]
    private ExposureState ub;

    [Group(0), BindingMode(BindingType.Storage)]
    private Histogram histogram;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var size = textureDimensions(uScene);
        var pixel = id.xy * 2u;
        if (pixel.x < size.x && pixel.y < size.y)
        {
            var color = textureLoad(uScene, pixel, 0);
            var luminance = dot(color.rgb, vec3(0.2126f, 0.7152f, 0.0722f)) / ub.Exposure;
            if (color.a > 0.5f && luminance > 1.6e-5f)
            {
                var position = clamp((log2(luminance) + 16.0f) * 8.0f - 0.5f, 1.0f, 254.0f);
                var bin = u32(position);
                var next = u32((position - f32(bin)) * 256.0f);
                atomicAdd(ref histogram.Bins[bin], 256u - next);
                atomicAdd(ref histogram.Bins[bin + 1u], next);
            }
            else
            {
                atomicAdd(ref histogram.Bins[0], 256u);
            }
        }
    }
}
