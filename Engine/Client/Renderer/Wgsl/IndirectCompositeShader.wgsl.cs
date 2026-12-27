using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Adds the sky's and indirect light, and what is mirrored from elsewhere on the screen, to what <see cref="PbrMaterialShader"/> shaded, and writes the lit color. Alpha is how
/// much of the pixel geometry covers.
/// </summary>
[GenerateShader]
[WgslImport(typeof(SceneUniform))]
[WgslImport(typeof(SkyDiffuseUniforms))]
[WgslImport(typeof(ProbeData))]
[WgslImport(typeof(ProbesBuffer))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(SkyDiffuseCommon))]
[WgslImport(typeof(ProbeCommon))]
public partial class IndirectCompositeShader
{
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

    // From ReflectionPipeline: light mirrored from elsewhere on the screen in rgb, how much of all that is in alpha. A
    // single texel while there is none.
    [Group(0)] private readonly texture_2d<f32> uReflections = null!;

    // Single-sample G-buffer depth for reconstructing world position when sampling local room probes.
    [Group(0)] private readonly texture_depth_2d uDepth = null!;

    // Local room irradiance probes from ProbePipeline.
    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ProbesBuffer probesBuffer;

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

        var depth = textureLoad(uDepth, pixel, 0);
        var projZ = (ubScene.Projection * vec4(0.0f, 0.0f, 1.0f, 0.0f)).z;
        var projW = (ubScene.Projection * vec4(0.0f, 0.0f, 0.0f, 1.0f)).z;
        var viewZ = -projW / max(depth + projZ, 1e-6f);
        var viewPos = vec3(ndc / projectionScale * (-viewZ), viewZ);
        var viewCol0 = (ubScene.View * vec4(1.0f, 0.0f, 0.0f, 0.0f)).xyz;
        var viewCol1 = (ubScene.View * vec4(0.0f, 1.0f, 0.0f, 0.0f)).xyz;
        var viewCol2 = (ubScene.View * vec4(0.0f, 0.0f, 1.0f, 0.0f)).xyz;
        var worldPos = ubScene.CameraPosition + vec3(
            dot(viewCol0, viewPos),
            dot(viewCol1, viewPos),
            dot(viewCol2, viewPos));

        var skyDiffuseRaw = SkyDiffuseCommon.SkyDiffuse(ubSky, N);
        var envDiffuse = vec3(0.0f);
        var probeRemaining = 1.0f;
        for (var pi = 0u; pi < probesBuffer.Count && probeRemaining > 1e-4f; pi++)
        {
            var slot = ProbeCommon.ProbeSlot(probesBuffer.Order0, probesBuffer.Order1, pi);
            var probe = probesBuffer.Items[slot];
            var pw = ProbeCommon.ProbeWeight(probe, worldPos);
            if (pw > 0.0f)
            {
                var take = min(pw, probeRemaining);
                envDiffuse += ProbeCommon.ProbeDiffuse(probe, N) * take;
                probeRemaining = probeRemaining - take;
            }
        }

        envDiffuse += skyDiffuseRaw * probeRemaining;
        var skyDiffuse = (envDiffuse + ubScene.AmbientColor) * (indirectLight.a * (1.0f - metallic));
        // Rays that met something on the screen know what is in the way; the rest is mirrored from around the scene.
        var reflections = textureLoad(uReflections, min(pixel, vec2i(textureDimensions(uReflections)) - 1), 0);
        var reflectedShare = ShaderCommon.ReflectedShare(NdotV, roughness);
        // Metals keep their base color in the albedo.
        var mirrored = mix(vec3(0.04f), albedo.rgb / direct.a, metallic) * reflectedShare.x + reflectedShare.y;
        var color = direct.rgb + (skyDiffuse + indirectLight.rgb) * albedo.rgb + reflections.rgb * mirrored * direct.a +
                    mirroredSky.rgb * ((1.0f - reflections.a) * ShaderCommon.ReflectionVisibility(NdotV, indirectLight.a, roughness));
        return vec4(ShaderCommon.StorableLight(color), direct.a);
    }
}
