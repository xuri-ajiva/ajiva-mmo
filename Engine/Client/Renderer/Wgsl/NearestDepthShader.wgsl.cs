using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Writes one level of the pyramid <see cref="ReflectionTraceShader"/> crosses the screen with: each texel holds the
/// nearest depth of those below it, so a ray in front of a texel is in front of everything it covers.
/// </summary>
[GenerateShader]
public partial class NearestDepthShader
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
            // Sizes round down, so the last texel of an odd row covers three.
            var finer = textureDimensions(uFiner);
            var first = id.xy * 2u;
            var endX = select(first.x + 2u, finer.x, id.x + 1u == size.x);
            var endY = select(first.y + 2u, finer.y, id.y + 1u == size.y);

            var nearest = 0.0f;
            for (var y = first.y; y < endY; y++)
            {
                for (var x = first.x; x < endX; x++)
                {
                    nearest = max(nearest, textureLoad(uFiner, vec2u(x, y), 0).r);
                }
            }

            textureStore(uLevel, id.xy, vec4(nearest, 0.0f, 0.0f, 0.0f));
        }
    }
}
