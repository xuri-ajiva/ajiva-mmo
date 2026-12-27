using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Focuses, for <see cref="Engine.Client.Renderer.DepthOfField"/>: at a given distance, or on what is nearest around the middle of
/// the picture, which is more often what one looks at than what is right in the middle.
/// </summary>
[GenerateShader]
[WgslImport(typeof(DefocusUniforms))]
public partial class DefocusFocusShader
{
    public partial struct StateBuffer(
        f32 nearness,
        f32 padding0,
        f32 padding1,
        f32 padding2
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private DefocusUniforms ub;

    [Group(0)] private readonly texture_depth_2d uDepth = null!;

    [Group(0), BindingMode(BindingType.Storage)]
    private StateBuffer state;

    [ComputeShader]
    [WorkgroupSize(1)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        const f32 furthest = 1e-4f; // Focused on 10 km and more, everything far away is sharp.
        const i32 reach = 4;
        var wanted = 1.0f / max(ub.FocusDistance, 0.01f);
        if (ub.FocusDistance <= 0.0f)
        {
            var size = vec2(textureDimensions(uDepth));
            var nearest = 0.0f;
            for (var y = -reach; y <= reach; y++)
            {
                for (var x = -reach; x <= reach; x++)
                {
                    // Within 4 % of the picture's height.
                    var at = vec2f(size) * 0.5f + vec2(f32(x), f32(y)) * (0.01f * f32(size.y));
                    nearest = max(nearest, textureLoad(uDepth, vec2i(at), 0));
                }
            }

            wanted = max(max(nearest + ub.DepthOffset, 0.0f) / ub.DepthScale, furthest);
        }

        var share = ub.FocusShare;
        if (state.Nearness < 0.0f || ub.FocusDistance > 0.0f)
        {
            share = 1.0f;
        }

        state.Nearness = mix(state.Nearness, wanted, share);
    }
}
