using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Frustum test shared by instance and meshlet culling shaders.</summary>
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
}
