using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Adds the sky's and indirect light to what <see cref="PbrMaterialShader"/> shaded, and writes the lit color. Alpha is how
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

    /// <summary>The sky's light on matt surfaces; see <see cref="SkyIrradianceShader"/>, which writes it.</summary>
    public partial struct SkyDiffuseUniforms(
        vec4 c0,
        vec4 c1,
        vec4 c2,
        vec4 c3,
        vec4 c4,
        vec4 c5,
        vec4 c6,
        vec4 c7,
        vec4 c8
    );

    public partial struct FullscreenVaryings(
        [Builtin("position")] vec4 position
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(0), BindingMode(BindingType.Uniform)]
    private SkyDiffuseUniforms ubSky;

    // The targets of PbrMaterialShader.
    [Group(0)] private readonly texture_2d<f32> uDirectLight = null!;
    [Group(0)] private readonly texture_2d<f32> uAlbedo = null!;
    [Group(0)] private readonly texture_2d<f32> uWorldNormal = null!;
    [Group(0)] private readonly texture_2d<f32> uMirroredSky = null!;

    // From IndirectLightPipeline, one texel per pixel: indirect light in rgb, sky visibility in alpha.
    [Group(0)] private readonly texture_2d<f32> uIndirectLight = null!;

    [VertexShader]
    public FullscreenVaryings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        var uv = vec2f(f32((vertexIndex << 1) & 2u), f32(vertexIndex & 2u));
        return new FullscreenVaryings(vec4f(uv * 2.0f - 1.0f, 0.0f, 1.0f));
    }

    /// <summary>The sky's light a white matt surface reflects.</summary>
    private vec3 SkyDiffuse(vec3 N)
    {
        var light = ubSky.C0 + ubSky.C1 * N.y + ubSky.C2 * N.z + ubSky.C3 * N.x + ubSky.C4 * (N.x * N.y) +
                    ubSky.C5 * (N.y * N.z) + ubSky.C6 * (3.0f * N.z * N.z - 1.0f) + ubSky.C7 * (N.x * N.z) +
                    ubSky.C8 * (N.x * N.x - N.y * N.y);
        return max(light.rgb, vec3(0.0f));
    }

    /// <summary>
    /// How much of the sky a reflection sees where <paramref name="visibility"/> of it lights the surface: smooth
    /// surfaces look past nearby occluders (Lagarde and de Rousiers, "Moving Frostbite to Physically Based Rendering",
    /// 2014).
    /// </summary>
    private f32 ReflectionVisibility(f32 NdotV, f32 visibility, f32 roughness)
    {
        return clamp(pow(NdotV + visibility, exp2(-16.0f * roughness - 1.0f)) - 1.0f + visibility, 0.0f, 1.0f);
    }

    [FragmentShader]
    public vec4 fs_main(FullscreenVaryings v)
    {
        var pixel = vec2i(floor(v.Position.xy));
        var direct = textureLoad(uDirectLight, pixel, 0);
        var indirectLight = textureLoad(uIndirectLight, pixel, 0);
        if (direct.a == 0.0f)
        {
            return vec4(0.0f);
        }

        // Metalness and roughness are averages over the surfaces in the pixel; the normal is the main one's.
        var albedo = textureLoad(uAlbedo, pixel, 0);
        var mirroredSky = textureLoad(uMirroredSky, pixel, 0);
        var metallic = albedo.a / direct.a;
        var roughness = mirroredSky.a / direct.a;
        var N = normalize(textureLoad(uWorldNormal, pixel, 0).xyz * 2.0f - 1.0f);

        // In view space, where the ray through the pixel needs only the projection's scale.
        var projectionScale = (ubScene.Projection * vec4(1.0f, 1.0f, 0.0f, 0.0f)).xy;
        var ndc = vec2(v.Position.x / ubScene.ViewportSize.x, 1.0f - v.Position.y / ubScene.ViewportSize.y) * 2.0f - 1.0f;
        var ray = normalize(vec3(ndc / projectionScale, -1.0f));
        var NdotV = clamp(-dot((ubScene.View * vec4(N, 0.0f)).xyz, ray), 0.0f, 1.0f);

        var skyDiffuse = (SkyDiffuse(N) + ubScene.AmbientColor) * (indirectLight.a * (1.0f - metallic));
        var color = direct.rgb + (skyDiffuse + indirectLight.rgb) * albedo.rgb +
                    mirroredSky.rgb * ReflectionVisibility(NdotV, indirectLight.a, roughness);
        return vec4(color, direct.a);
    }
}
