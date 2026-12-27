using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Writes one level of a depth pyramid from the next finer one: each texel holds the farthest depth of the four below
/// it, so what lies behind a texel is hidden behind everything it covers.
/// </summary>
[GenerateShader]
public partial class DepthPyramidReduceShader
{
    [Group(0)] private readonly texture_2d<f32> uFiner = null!;
    [Group(0)] private readonly texture_storage_2d<r32float, write> uLevel = null!;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var size = textureDimensions(uLevel);
        if (id.x < size.x && id.y < size.y)
        {
            // A side that is down to one texel stays there.
            var a = id.xy * 2u;
            var b = min(a + 1u, textureDimensions(uFiner) - 1u);
            var farthest = min(min(textureLoad(uFiner, a, 0).r, textureLoad(uFiner, b, 0).r),
                min(textureLoad(uFiner, vec2u(a.x, b.y), 0).r, textureLoad(uFiner, vec2u(b.x, a.y), 0).r));
            textureStore(uLevel, id.xy, vec4(farthest, 0.0f, 0.0f, 0.0f));
        }
    }
}
