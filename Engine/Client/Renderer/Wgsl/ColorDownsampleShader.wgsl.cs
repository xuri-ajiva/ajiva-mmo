using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>Fills one level of <see cref="Engine.Client.Renderer.Pipelines.ColorPyramid"/> from an image about twice as large.</summary>
[GenerateShader]
public partial class ColorDownsampleShader
{
    [Group(0)] private readonly texture_2d<f32> uFiner = null!;
    [Group(0)] private readonly sampler uLinear = null!;
    [Group(0)] private readonly texture_storage_2d<rgba16float, write> uLevel = null!;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var size = textureDimensions(uLevel);
        if (id.x < size.x && id.y < size.y)
        {
            // Between four texels, so one filtered read is their average.
            var uv = (vec2(f32(id.x), f32(id.y)) + 0.5f) / vec2(f32(size.x), f32(size.y));
            textureStore(uLevel, id.xy, textureSampleLevel(uFiner, uLinear, uv, 0.0f));
        }
    }
}
