using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Adds ambient and indirect light to what <see cref="PbrMaterialShader"/> shaded, and writes the lit color. Alpha is how
/// much of the pixel geometry covers.
/// </summary>
[GenerateShader]
public partial class IndirectCompositeShader
{
    public partial struct SceneUniform(
        mat4 view,
        mat4 projection,
        vec3 cameraPosition,
        f32 time,
        vec3 ambientColor,
        u32 lightCount,
        uvec3 clusterCounts,
        f32 sliceNear,
        vec2 viewportSize,
        f32 sliceFar,
        u32 padding0
    );

    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(0)] private readonly texture_2d<f32> uDirectLight = null!;
    [Group(0)] private readonly texture_2d<f32> uAlbedo = null!;

    // From IndirectLightPipeline, one texel per pixel: indirect light in rgb, sky visibility in alpha.
    [Group(0)] private readonly texture_2d<f32> uIndirectLight = null!;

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
        var direct = textureLoad(uDirectLight, pixel, 0);
        var indirectLight = textureLoad(uIndirectLight, pixel, 0);
        // PROTOTYPE: one constant ambient light from every direction, through the sky share the bitmask pass found.
        // A real version samples image-based lighting there.
        var arriving = ubScene.AmbientColor * indirectLight.a + indirectLight.rgb;
        return vec4(direct.rgb + arriving * textureLoad(uAlbedo, pixel, 0).rgb, direct.a);
    }
}
