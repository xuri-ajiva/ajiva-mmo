using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Copies a finished screen-space texture 1:1 into a render target of another format (for example BGRA8Unorm into a
/// browser canvas whose preferred format is RGBA8Unorm).
/// </summary>
[GenerateShader]
public partial class BlitShader
{
    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    [Group(0)] private readonly texture_2d<f32> uSource = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var corner = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(corner * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    [FragmentShader]
    public vec4 fs_main(FullscreenVaryings v)
    {
        return textureLoad(uSource, vec2i(floor(v.Position.xy)), 0);
    }
}
