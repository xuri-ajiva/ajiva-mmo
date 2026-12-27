using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>Fills one level of a cube map from the next finer one: each texel is the average of four.</summary>
[GenerateShader]
public partial class CubeDownsampleShader
{
    [Group(0)] private readonly texture_2d_array<f32> uFiner = null!;
    [Group(0)] private readonly texture_storage_2d_array<rgba16float, write> uLevel = null!;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var size = textureDimensions(uLevel);
        if (id.x < size.x && id.y < size.y)
        {
            var a = id.xy * 2u;
            var sum = textureLoad(uFiner, a, id.z, 0) + textureLoad(uFiner, a + vec2u(1u, 0u), id.z, 0) +
                      textureLoad(uFiner, a + vec2u(0u, 1u), id.z, 0) + textureLoad(uFiner, a + vec2u(1u, 1u), id.z, 0);
            textureStore(uLevel, id.xy, id.z, sum * 0.25f);
        }
    }
}
