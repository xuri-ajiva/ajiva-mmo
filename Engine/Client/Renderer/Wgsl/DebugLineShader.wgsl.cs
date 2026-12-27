using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>Lines in the world for looking at things, into the overlay. What is behind the scene shows faintly.</summary>
[GenerateShader]
[WgslImport(typeof(LineVertex))]
public partial class DebugLineShader
{
    public partial struct SceneUniform(
        mat4 view,
        mat4 projection
    );

    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec4 color
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(0)] private readonly texture_depth_2d uDepth = null!;

    [VertexShader]
    public Varyings vs_main(LineVertex a)
    {
        return new Varyings(
            ubScene.Projection * (ubScene.View * vec4(a.Position, 1.0f)),
            a.Color
        );
    }

    [FragmentShader]
    public vec4 fs_main(Varyings v)
    {
        // Depth is reversed: nearer is larger. The tolerance grows with distance, so a line on a surface isn't behind it.
        var scene = textureLoad(uDepth, vec2i(v.Position.xy), 0);
        var hidden = v.Position.z < scene * 0.995f;
        var alpha = v.Color.a * select(1.0f, 0.2f, hidden);
        return vec4(v.Color.rgb * alpha, alpha);
    }
}
