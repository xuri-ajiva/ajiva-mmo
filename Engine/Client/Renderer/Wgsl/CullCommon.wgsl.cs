using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Tests shared by instance and meshlet culling shaders.</summary>
[GenerateWgsl]
public static partial class CullCommon
{
    public static bool InView(ViewUniforms ubView, vec4 sphere)
    {
        var c = vec4(sphere.xyz, 1.0f);
        var nearest = min(min(min(dot(ubView.Plane0, c), dot(ubView.Plane1, c)),
            min(dot(ubView.Plane2, c), dot(ubView.Plane3, c))), min(dot(ubView.Plane4, c), dot(ubView.Plane5, c)));
        return nearest >= -sphere.w;
    }

    /// <summary>
    /// Whether an error anywhere in a sphere goes unseen; both in the world. A larger error in a sphere around this one
    /// never does if this one doesn't.
    /// </summary>
    public static bool Unseen(ViewUniforms ubView, vec4 sphere, f32 error)
    {
        var nearest = max(length(ubView.Eye.xyz - sphere.xyz) - sphere.w, 0.0f);
        return error * ubView.LodScale <= select(1.0f, nearest, ubView.Eye.w != 0.0f);
    }

    /// <summary>Whether an error somewhere in a sphere may go unseen.</summary>
    public static bool MaybeUnseen(ViewUniforms ubView, vec4 sphere, f32 error)
    {
        var farthest = length(ubView.Eye.xyz - sphere.xyz) + sphere.w;
        return error * ubView.LodScale <= select(1.0f, farthest, ubView.Eye.w != 0.0f);
    }
}
