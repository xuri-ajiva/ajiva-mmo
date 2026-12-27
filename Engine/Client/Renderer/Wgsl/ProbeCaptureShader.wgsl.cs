using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Renders static scene meshes into one face of a reflection/irradiance probe capture cubemap (direct sun with shadows
/// and stained glass, point lights with shadows, emissive, and ambient). Shares groups 1 and 2 with <see cref="PbrGBufferShader"/>.
/// </summary>
[GenerateShader]
[WgslImport(typeof(ProbeCaptureUniform))]
[WgslImport(typeof(PbrMaterial))]
[WgslImport(typeof(MaterialsBuffer))]
[WgslImport(typeof(SceneInstance))]
[WgslImport(typeof(InstancesBuffer))]
[WgslImport(typeof(VisibleMeshlet))]
[WgslImport(typeof(VisibleMeshletsBuffer))]
[WgslImport(typeof(MeshletDataBuffer))]
[WgslImport(typeof(MeshVertex))]
[WgslImport(typeof(VerticesBuffer))]
[WgslImport(typeof(LightData))]
[WgslImport(typeof(LightsBuffer))]
[WgslImport(typeof(ShadowUniforms))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(PatternedSurface))]
[WgslImport(typeof(SurfacePatterns))]
[WgslImport(typeof(ShadowCommon))]
public partial class ProbeCaptureShader
{
    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec4 worldPosition,
        vec2 texCoord0,
        vec2 texCoord1,
        vec3 worldNormal,
        vec3 worldTangent,
        vec3 worldBitangent,
        u32 materialIndex
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private ProbeCaptureUniform ubCapture;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer lightsBuffer;

    [Group(0), BindingMode(BindingType.Uniform)]
    private ShadowUniforms ubShadow;

    [Group(0)] private readonly texture_depth_2d_array uShadowMap = null!;

    [Group(0), BindingMode(BindingType.Comparison)]
    private readonly sampler_comparison uShadowSampler = null!;

    [Group(0)] private readonly texture_2d_array<f32> uGlassMap = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uGlassSampler = null!;

    [Group(0)] private readonly texture_depth_cube_array uLightShadows1 = null!;
    [Group(0)] private readonly texture_depth_cube_array uLightShadows2 = null!;
    [Group(0)] private readonly texture_depth_cube_array uLightShadows3 = null!;

    [Group(0), BindingMode(BindingType.Comparison)]
    private readonly sampler_comparison uLightShadowSampler = null!;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private MaterialsBuffer materials;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private InstancesBuffer instances;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletDataBuffer meshletData;

    [Group(1), BindingMode(BindingType.ReadOnlyStorage)]
    private VerticesBuffer vertices;

    [Group(2), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    [Group(2)] private readonly texture_2d<f32> uBaseColorTexture = null!;
    [Group(2)] private readonly texture_2d<f32> uNormalTexture = null!;
    [Group(2)] private readonly texture_2d<f32> uMetallicRoughnessTexture = null!;
    [Group(2)] private readonly texture_2d<f32> uEmissiveTexture = null!;
    [Group(2)] private readonly texture_2d<f32> uOcclusionTexture = null!;

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 index)
    {
        var meshlet = visibleMeshlets.Items[index >> 8];
        var i = instances.Items[meshlet.Instance];
        var a = vertices.Items[meshletData.Items[meshlet.FirstVertex + (index & 255u)]];
        var instanceTransform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);

        var worldPos = instanceTransform * vec4(a.PositionX, a.PositionY, a.PositionZ, 1.0f);
        var clipPos = ubCapture.ViewProjection * worldPos;

        var normalMatrix = mat3x3f(vec4(instanceTransform[0]).xyz, vec4(instanceTransform[1]).xyz,
            vec4(instanceTransform[2]).xyz);
        var worldNormal = normalize(normalMatrix * vec3(a.NormalX, a.NormalY, a.NormalZ));
        var worldTangent = normalize(normalMatrix * vec3(a.TangentX, a.TangentY, a.TangentZ));
        var worldBitangent = normalize(cross(worldNormal, worldTangent) * a.TangentW);

        return new Varyings(
            clipPos,
            worldPos,
            vec2(a.Tex0CoordX, a.Tex0CoordY),
            vec2(a.Tex1CoordX, a.Tex1CoordY),
            worldNormal,
            worldTangent,
            worldBitangent,
            i.MaterialIndex);
    }

    [FragmentShader]
    public vec4 fs_main(Varyings v, [Builtin("front_facing")] bool frontFacing)
    {
        const u32 TEX_BASECOLOR = 1u;
        const u32 TEX_NORMAL = 2u;
        const u32 TEX_METALLIC_ROUGHNESS = 4u;
        const u32 TEX_EMISSIVE = 8u;
        const u32 TEX_OCCLUSION = 16u;

        var material = materials.Items[v.MaterialIndex];
        var flags = material.TextureFlags;
        var positionDx = dpdx(v.WorldPosition.xyz);
        var positionDy = dpdy(v.WorldPosition.xyz);

        var baseColorTexel = textureSample(uBaseColorTexture, uSampler, ShaderCommon.UvFor(flags, TEX_BASECOLOR, v.TexCoord0, v.TexCoord1));
        var normalTexel = textureSample(uNormalTexture, uSampler, ShaderCommon.UvFor(flags, TEX_NORMAL, v.TexCoord0, v.TexCoord1));
        var metallicRoughnessTexel = textureSample(uMetallicRoughnessTexture, uSampler, ShaderCommon.UvFor(flags, TEX_METALLIC_ROUGHNESS, v.TexCoord0, v.TexCoord1));
        var emissiveTexel = textureSample(uEmissiveTexture, uSampler, ShaderCommon.UvFor(flags, TEX_EMISSIVE, v.TexCoord0, v.TexCoord1));
        var occlusionTexel = textureSample(uOcclusionTexture, uSampler, ShaderCommon.UvFor(flags, TEX_OCCLUSION, v.TexCoord0, v.TexCoord1));

        var geometricNormal = normalize(v.WorldNormal);
        var baseColor = material.BaseColorFactor;
        var pattern = SurfacePatterns.PatternAt(material.Pattern, material.PatternScale, material.Wetness, v.WorldPosition.xyz,
            geometricNormal, positionDx, positionDy, ubCapture.ProbePosition - v.WorldPosition.xyz, false);
        baseColor = vec4(baseColor.rgb * pattern.Color, baseColor.a);
        if (ShaderCommon.HasTexture(flags, TEX_BASECOLOR))
        {
            baseColor = baseColor * baseColorTexel;
        }

        if (material.AlphaMode == 1u /* Mask */ && baseColor.a < material.AlphaCutoff)
        {
            discard();
        }

        var N = pattern.Normal;
        if (ShaderCommon.HasTexture(flags, TEX_NORMAL))
        {
            var xy = normalTexel.xy * 2.0f - 1.0f;
            var z = sqrt(clamp(1.0f - dot(xy, xy), 0.0f, 1.0f));
            var tbn = mat3x3f(normalize(v.WorldTangent), normalize(v.WorldBitangent), N);
            N = normalize(tbn * vec3(xy * material.NormalScale, z));
        }

        if (!frontFacing)
        {
            N = -N;
            geometricNormal = -geometricNormal;
        }

        var metallic = material.MetallicFactor;
        var roughness = material.RoughnessFactor * pattern.Roughness;
        var ao = 1.0f;
        if (ShaderCommon.HasTexture(flags, TEX_METALLIC_ROUGHNESS))
        {
            roughness = roughness * metallicRoughnessTexel.g;
            metallic = metallic * metallicRoughnessTexel.b;
        }

        if (ShaderCommon.HasTexture(flags, TEX_OCCLUSION))
        {
            ao = 1.0f + material.OcclusionStrength * (occlusionTexel.r - 1.0f);
        }

        roughness = clamp(roughness, 0.08f, 1.0f);
        metallic = clamp(metallic, 0.0f, 1.0f);
        ao = clamp(ao, 0.0f, 1.0f);

        var emissive = material.EmissiveFactor;
        if (ShaderCommon.HasTexture(flags, TEX_EMISSIVE))
        {
            emissive = emissive * emissiveTexel.rgb;
        }

        var P = v.WorldPosition.xyz;
        var V = normalize(ubCapture.ProbePosition - P);
        var viewDepth = length(ubCapture.ProbePosition - P);
        var turn = ShaderCommon.NoiseAngle(v.Position.xy);

        var color = emissive + ubCapture.AmbientColor * baseColor.rgb * (ao * (1.0f - metallic));

        for (var i = 0u; i < ubCapture.LightCount; i++)
        {
            var light = lightsBuffer.Lights[i];
            if (light.Type == 0u)
            {
                var L = normalize(-light.Position);
                var shadow = vec3(1.0f);
                if (i == ubShadow.LightIndex && dot(N, L) > 0.0f)
                {
                    shadow = ShadowCommon.SunShadow(ubShadow, uShadowMap, uShadowSampler, uGlassMap, uGlassSampler,
                        P, geometricNormal, L, viewDepth, turn, false);
                }

                color += ShaderCommon.ShadePbr(N, V, L, light.Color * shadow, baseColor.rgb, metallic, roughness);
                continue;
            }

            var toLight = light.Position - P;
            var distanceSqr = dot(toLight, toLight);
            if (distanceSqr > light.Radius * light.Radius)
            {
                continue;
            }

            var falloff = pow(max(0.0f, 1.0f - pow(sqrt(distanceSqr) / light.Radius, 4.0f)), 2.0f);
            var radiance = light.Color * (falloff * ShaderCommon.ConeShare(light.Cone, normalize(toLight)) / max(distanceSqr, 1e-4f));
            if (light.ShadowMap != 0u && dot(N, toLight) > 0.0f)
            {
                radiance = radiance * ShadowCommon.PointShadow(light, uLightShadows1, uLightShadows2, uLightShadows3,
                    uLightShadowSampler, P, geometricNormal, turn);
            }

            color += ShaderCommon.ShadeLamp(N, V, normalize(toLight), radiance, baseColor.rgb, metallic, roughness,
                light.Size / sqrt(max(distanceSqr, 1e-4f)), light.Dullness);
        }

        // Clamp extreme single-texel HDR spikes so prefiltered reflections stay free of ringing/fireflies.
        return vec4(min(color, vec3(32.0f)), 1.0f);
    }
}
