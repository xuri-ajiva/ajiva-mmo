using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Spherical-harmonics sky irradiance lookup shared by lighting and indirect composite shaders.</summary>
[GenerateWgsl]
public static partial class SkyDiffuseCommon
{
    /// <summary>The sky's light a white matt surface reflects.</summary>
    public static vec3 SkyDiffuse(SkyDiffuseUniforms ubSky, vec3 N)
    {
        var light = ubSky.C0 + ubSky.C1 * N.y + ubSky.C2 * N.z + ubSky.C3 * N.x + ubSky.C4 * (N.x * N.y) +
                    ubSky.C5 * (N.y * N.z) + ubSky.C6 * (3.0f * N.z * N.z - 1.0f) + ubSky.C7 * (N.x * N.z) +
                    ubSky.C8 * (N.x * N.x - N.y * N.y);
        return max(light.rgb, vec3(0.0f));
    }
}
