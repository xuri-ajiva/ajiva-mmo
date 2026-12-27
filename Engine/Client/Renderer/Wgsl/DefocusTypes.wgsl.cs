using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Of all passes of <see cref="Engine.Client.Renderer.Pipelines.DefocusPipeline"/>. Pixels are those of half the picture's size.</summary>
[GenerateWgsl]
public partial struct DefocusUniforms(
    // Of the picture in half size.
    vec2 size,
    // Reversed-Z projection parameters: view depth = scale / (depth + offset).
    f32 depthScale,
    f32 depthOffset,
    // The radius in pixels of a point far away when focusing at 1 metre.
    f32 discScale,
    f32 mostRadius,
    // In metres; 0 to find it.
    f32 focusDistance,
    // How much of the way to a new focus to go in this frame.
    f32 focusShare,
    // Engine.Client.Renderer.DefocusBlur
    u32 blur,
    u32 mostLamps,
    u32 padding0,
    u32 padding1
);

/// <summary>What the lens is focused on, kept from frame to frame.</summary>
[GenerateWgsl]
public partial struct FocusState(
    // 1 / distance, because that is what blur is proportional to; negative before the first frame.
    f32 nearness,
    f32 padding0,
    f32 padding1,
    f32 padding2
);

/// <summary>A small bright thing out of focus that is drawn as a disc.</summary>
[GenerateWgsl]
public partial struct DefocusedLamp(
    // In pixels.
    vec2 position,
    f32 radius,
    f32 padding,
    // Of each pixel of the disc.
    vec4 light
);

[GenerateWgsl]
public partial struct DefocusedLampsBuffer(
    DefocusedLamp[] items
);

[GenerateWgsl]
public static partial class DefocusCommon
{
    /// <summary>The radius in pixels of what a point becomes, positive behind the focus and negative before it.</summary>
    public static f32 DiscRadius(DefocusUniforms ub, f32 nearness, f32 depth)
    {
        // 1 / view depth. The sky has depth 0 and is as far as it gets.
        var here = max(depth + ub.DepthOffset, 0.0f) / ub.DepthScale;
        return clamp(ub.DiscScale * (nearness - here), -ub.MostRadius, ub.MostRadius);
    }

    public static f32 Brightness(vec3 light)
    {
        return max(light.r, max(light.g, light.b));
    }
}
