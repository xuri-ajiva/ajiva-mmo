using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary><see cref="DepthPyramidCopyShader"/> for a multisampled depth buffer: the farthest of all samples.</summary>
[GenerateShader]
public partial class DepthPyramidCopyMultisampledShader
{
    [Group(0)] private readonly texture_depth_multisampled_2d uDepth = null!;
    [Group(0)] private readonly texture_storage_2d<r32float, write> uLevel = null!;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var size = textureDimensions(uLevel);
        if (id.x < size.x && id.y < size.y)
        {
            var depthSize = textureDimensions(uDepth);
            var first = id.xy * depthSize / size;
            var end = ((id.xy + 1u) * depthSize + size - 1u) / size;
            var farthest = 1.0f;
            for (var y = first.y; y < end.y; y++)
            {
                for (var x = first.x; x < end.x; x++)
                {
                    for (var s = 0u; s < 4u; s++) // VisibilityPipeline.SampleCount
                    {
                        farthest = min(farthest, textureLoad(uDepth, vec2u(x, y), s));
                    }
                }
            }

            textureStore(uLevel, id.xy, vec4(farthest, 0.0f, 0.0f, 0.0f));
        }
    }
}
