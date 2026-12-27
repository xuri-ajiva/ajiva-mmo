using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// One step up in <see cref="Engine.Client.Renderer.Pipelines.BlurChain"/>: enlarges a level with a 3x3 tent, which hides its
/// texels. The pipeline blends the result into the next finer level.
/// </summary>
[GenerateShader]
public partial class BlurUpShader
{
    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position,
        [Location(0)] vec2 uv
    );

    [Group(0)] private readonly texture_2d<f32> uCoarser = null!;
    [Group(0)] private readonly sampler uLinear = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var corner = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(corner * 2.0f - 1.0f, 0.0f, 1.0f), vec2f(corner.x, 1.0f - corner.y));
    }

    private vec4 Read(vec2 uv)
    {
        return textureSampleLevel(uCoarser, uLinear, uv, 0.0f);
    }

    [FragmentShader]
    public vec4 fs_main(FullscreenVaryings v)
    {
        var size = textureDimensions(uCoarser);
        var t = 1.0f / vec2f(f32(size.x), f32(size.y));
        var uv = v.Uv;
        var corners = Read(uv + vec2f(-1.0f, -1.0f) * t) + Read(uv + vec2f(1.0f, -1.0f) * t) +
                      Read(uv + vec2f(-1.0f, 1.0f) * t) + Read(uv + vec2f(1.0f, 1.0f) * t);
        var edges = Read(uv + vec2f(0.0f, -1.0f) * t) + Read(uv + vec2f(-1.0f, 0.0f) * t) +
                    Read(uv + vec2f(1.0f, 0.0f) * t) + Read(uv + vec2f(0.0f, 1.0f) * t);
        return (Read(uv) * 4.0f + edges * 2.0f + corners) / 16.0f;
    }
}
