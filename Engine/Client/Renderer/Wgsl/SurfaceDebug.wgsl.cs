using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>The colors of <see cref="Engine.Client.Renderer.SurfaceView"/>.</summary>
[GenerateWgsl]
public static partial class SurfaceDebug
{
    private static vec3 Hue(f32 turn)
    {
        return clamp(abs(fract(vec3(turn) + vec3(0.0f, 0.6666667f, 0.3333333f)) * 6.0f - 3.0f) - 1.0f, vec3(0.0f), vec3(1.0f));
    }

    /// <summary>Spreads numbers next to each other over all colors, light and dark.</summary>
    private static vec3 AnyColor(u32 number)
    {
        var mixed = (number ^ (number >> 16)) * 73244475u;
        mixed = (mixed ^ (mixed >> 16)) * 73244475u;
        mixed = mixed ^ (mixed >> 16);
        return mix(vec3(1.0f), Hue(f32(mixed & 1023u) / 1024.0f), 0.8f) * (0.4f + 0.6f * f32((mixed >> 10) & 255u) / 255.0f);
    }

    /// <summary>What a surface glows with instead of being lit.</summary>
    /// <param name="view">Not <see cref="Engine.Client.Renderer.SurfaceView.Shaded"/>.</param>
    /// <param name="triangle">Its number in the meshlet.</param>
    /// <param name="textureFlags">Of the material, with what <see cref="Engine.Client.Renderer.Detail.LoadedDetail"/> says above them.</param>
    /// <param name="facing">1 where it faces the camera, 0 where it is seen from the side.</param>
    public static vec3 Glow(u32 view, VisibleMeshlet meshlet, u32 triangle, u32 textureFlags, f32 facing)
    {
        const u32 levels = 1u;
        const u32 meshlets = 2u;
        const u32 loaded = 4u;
        var color = AnyColor(meshlet.FirstTriangle + triangle);
        if (view == levels)
        {
            color = Hue(min(f32(meshlet.Level) / 12.0f, 0.85f));
        }

        if (view == meshlets)
        {
            color = AnyColor(meshlet.FirstTriangle);
        }

        if (view == loaded)
        {
            var state = (textureFlags >> 16) & 15u;
            color = Hue((5.0f - f32(clamp(state, 2u, 5u))) / 18.0f);
            if (state == 0u)
            {
                color = vec3(0.5f);
            }

            if (state == 1u)
            {
                color = Hue(0.3333333f);
            }

            if (state == 15u)
            {
                color = Hue(0.6f);
            }
        }

        return color * (0.15f + 0.45f * abs(facing));
    }
}
