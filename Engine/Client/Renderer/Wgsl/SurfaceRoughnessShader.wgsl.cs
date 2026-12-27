using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Brings the roughness that <see cref="PbrMaterialShader"/> added up to the G-buffer, where
/// <see cref="ReflectionTraceShader"/> looks for it.
/// </summary>
[GenerateShader]
public partial class SurfaceRoughnessShader
{
    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    // The targets of PbrMaterialShader.
    [Group(0)] private readonly texture_2d<f32> uDirectLight = null!;
    [Group(0)] private readonly texture_2d<f32> uMirroredSky = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    [FragmentShader]
    public vec4 fs_main(FullscreenVaryings v)
    {
        var pixel = vec2i(floor(v.Position.xy));
        var coverage = textureLoad(uDirectLight, pixel, 0).a;
        // Nothing there counts as rough, so no ray starts from it.
        var roughness = select(1.0f, textureLoad(uMirroredSky, pixel, 0).a / max(coverage, 0.01f), coverage > 0.0f);
        return vec4(0.0f, roughness, 0.0f, 1.0f);
    }
}
