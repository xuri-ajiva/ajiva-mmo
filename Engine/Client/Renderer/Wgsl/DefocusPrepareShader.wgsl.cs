using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// The picture in half size, with the radius of each pixel's disc in alpha. Of four pixels, those as sharp as the sharpest
/// count: what is in focus must not get into the blur around it.
/// </summary>
[GenerateShader]
[WgslImport(typeof(DefocusUniforms))]
[WgslImport(typeof(FocusState))]
[WgslImport(typeof(DefocusCommon))]
public partial class DefocusPrepareShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private DefocusUniforms ub;

    [Group(0), BindingMode(BindingType.Uniform)]
    private FocusState ubFocus;

    [Group(0)] private readonly texture_2d<f32> uScene = null!;
    [Group(0)] private readonly texture_depth_2d uDepth = null!;
    [Group(0)] private readonly texture_storage_2d<rgba16float, write> uHalf = null!;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var size = textureDimensions(uHalf);
        if (id.x < size.x && id.y < size.y)
        {
            var last = vec2i(textureDimensions(uScene)) - 1;
            var first = vec2i(id.xy) * 2;
            var p0 = min(first, last);
            var p1 = min(first + vec2i(1, 0), last);
            var p2 = min(first + vec2i(0, 1), last);
            var p3 = min(first + vec2i(1, 1), last);
            var radii = vec4(
                DefocusCommon.DiscRadius(ub, ubFocus.Nearness, textureLoad(uDepth, p0, 0)),
                DefocusCommon.DiscRadius(ub, ubFocus.Nearness, textureLoad(uDepth, p1, 0)),
                DefocusCommon.DiscRadius(ub, ubFocus.Nearness, textureLoad(uDepth, p2, 0)),
                DefocusCommon.DiscRadius(ub, ubFocus.Nearness, textureLoad(uDepth, p3, 0)));
            var radius = min(min(radii.x, radii.y), min(radii.z, radii.w));
            var shares = clamp(1.0f - (radii - radius) * 0.5f, vec4(0.0f), vec4(1.0f));
            var light = textureLoad(uScene, p0, 0).rgb * shares.x + textureLoad(uScene, p1, 0).rgb * shares.y +
                        textureLoad(uScene, p2, 0).rgb * shares.z + textureLoad(uScene, p3, 0).rgb * shares.w;
            textureStore(uHalf, id.xy, vec4(light / dot(shares, vec4(1.0f)), radius));
        }
    }
}
