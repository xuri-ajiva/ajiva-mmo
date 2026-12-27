using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Forward+ lit pass, multisampled: evaluates the material and lights it in one go, with only the lights
/// <see cref="ClusterLightCullingShader"/> found for the pixel's cluster. Writes linear light (emissive included) with
/// alpha 1, so the resolved alpha is how much of the pixel geometry covers. Masked materials cover samples in
/// proportion to their alpha (alpha to coverage) instead of all or none. Ids and normals come from
/// <see cref="PbrDepthPrepassShader"/>, ambient occlusion and indirect light from
/// <see cref="VisibilityBitmaskShader"/>.
/// Transparent materials are lit the same way but write to the targets of <see cref="Engine.Client.Renderer.Pipelines.WboitPipeline"/>
/// instead.
/// </summary>
/// <remarks>
/// Groups 1 and 2 must stay identical to <see cref="PbrGBufferShader"/>'s: the pipeline is built with that shader's
/// layouts, so one set of material bind groups serves both render paths.
/// </remarks>
[GenerateShader]
[WgslImport(typeof(SceneUniform))]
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
[WgslImport(typeof(ClusterLights))]
[WgslImport(typeof(ShadowUniforms))]
[WgslImport(typeof(SkyDiffuseUniforms))]
[WgslImport(typeof(FogUniforms))]
[WgslImport(typeof(ProbeData))]
[WgslImport(typeof(ProbesBuffer))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(PatternedSurface))]
[WgslImport(typeof(SurfacePatterns))]
[WgslImport(typeof(SurfaceLayers))]
[WgslImport(typeof(SurfaceDebug))]
[WgslImport(typeof(ShadowCommon))]
[WgslImport(typeof(SkyDiffuseCommon))]
[WgslImport(typeof(FogCommon))]
[WgslImport(typeof(ProbeCommon))]
public partial class PbrForwardShader
{
    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec4 worldPosition,
        vec2 texCoord0,
        vec2 texCoord1,
        vec3 worldNormal,
        vec3 worldTangent,
        vec3 worldBitangent,
        u32 materialIndex,
        u32 objectId,
        u32 instanceId,
        vec4 highlightColor,
        u32 index,
        // The size of the tangent's W: how far the surface is stretched, 1 at rest.
        f32 stretch
    );

    public partial struct LitTarget(
        // For transparent materials, the weighted sum's share: premultiplied color and opacity times the weight.
        vec4 color,
        // Only the transparent pass has a target for it.
        f32 opacity,
        [Builtin("sample_mask")] u32 coverage
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer lightsBuffer;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ClusterLights clusterLights;

    // From IndirectLightPipeline, one texel per pixel: indirect light in rgb, sky visibility in alpha.
    [Group(0)] private readonly texture_2d<f32> uIndirectLight = null!;

    // From ReflectionPipeline: light mirrored from elsewhere on the screen in rgb, how much of all that is in alpha. A
    // single texel when there are none.
    [Group(0)] private readonly texture_2d<f32> uReflections = null!;

    [Group(0), BindingMode(BindingType.Uniform)]
    private ShadowUniforms ubShadow;

    // One layer per cascade.
    [Group(0)] private readonly texture_depth_2d_array uShadowMap = null!;

    [Group(0), BindingMode(BindingType.Comparison)]
    private readonly sampler_comparison uShadowSampler = null!;

    // One layer per cascade, written by ShadowDepthShader's fragments: what glass lets through and how high it is.
    [Group(0)] private readonly texture_2d_array<f32> uGlassMap = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uGlassSampler = null!;

    [Group(0), BindingMode(BindingType.Uniform)]
    private SkyDiffuseUniforms ubSky;

    // The sky as surfaces reflect it, from SkyPipeline: the rougher, the higher the level.
    [Group(0)] private readonly texture_cube<f32> uSkyReflection = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uSkySampler = null!;

    // Cubes of reversed depth around point lights, from LightShadowPipeline, an array per size.
    [Group(0)] private readonly texture_depth_cube_array uLightShadows1 = null!;
    [Group(0)] private readonly texture_depth_cube_array uLightShadows2 = null!;
    [Group(0)] private readonly texture_depth_cube_array uLightShadows3 = null!;

    [Group(0), BindingMode(BindingType.Comparison)]
    private readonly sampler_comparison uLightShadowSampler = null!;

    [Group(0), BindingMode(BindingType.Uniform)]
    private FogUniforms ubFog;

    // See FogIntegrateShader.
    [Group(0)] private readonly texture_3d<f32> uFog = null!;

    // Local room reflection and irradiance probes from ProbePipeline.
    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ProbesBuffer probesBuffer;

    [Group(0)] private readonly texture_cube_array<f32> uProbeReflections = null!;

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
    // glTF packing: G roughness, B metallic.
    [Group(2)] private readonly texture_2d<f32> uMetallicRoughnessTexture = null!;
    [Group(2)] private readonly texture_2d<f32> uEmissiveTexture = null!;
    // glTF packing: R occlusion. Often the same texture as uMetallicRoughnessTexture (ORM).
    [Group(2)] private readonly texture_2d<f32> uOcclusionTexture = null!;

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 index)
    {
        // See MeshletIndexShader for what an index holds.
        var meshlet = visibleMeshlets.Items[index >> 8];
        var i = instances.Items[meshlet.Instance];
        var a = vertices.Items[meshletData.Items[meshlet.FirstVertex + (index & 255u)]];
        var instanceTransform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);

        var worldPos = instanceTransform * vec4(a.PositionX, a.PositionY, a.PositionZ, 1.0f);
        var clipPos = ubScene.Projection * ubScene.View * worldPos;

        // Upper 3x3 of the model matrix; right for rotation and uniform scale only.
        var normalMatrix = mat3x3f(vec4(instanceTransform[0]).xyz, vec4(instanceTransform[1]).xyz,
            vec4(instanceTransform[2]).xyz);

        var worldN = normalize(normalMatrix * vec3(a.NormalX, a.NormalY, a.NormalZ));
        var worldT = normalize(normalMatrix * vec3(a.TangentX, a.TangentY, a.TangentZ));
        var worldB = normalize(cross(worldN, worldT) * a.TangentW);

        return new Varyings(
            clipPos,
            worldPos,
            vec2(a.Tex0CoordX, a.Tex0CoordY),
            vec2(a.Tex1CoordX, a.Tex1CoordY),
            worldN,
            worldT,
            worldB,
            i.MaterialIndex,
            materials.Items[i.MaterialIndex].ObjectId,
            i.IndexInDraw,
            i.HighlightColor,
            index,
            abs(a.TangentW)
        );
    }

    /// <summary>
    /// How much a transparent surface counts in the weighted average of those over each other (McGuire and Bavoil,
    /// "Weighted Blended Order-Independent Transparency"): nearer ones more. The range keeps sums within 16-bit floats.
    /// </summary>
    private static f32 BlendWeight(f32 viewDepth)
    {
        return clamp(50.0f / (1.0f + pow(viewDepth / 5.0f, 2.0f) + pow(viewDepth / 200.0f, 6.0f)), 1e-2f, 50.0f);
    }

    [FragmentShader]
    public LitTarget fs_main(Varyings v, [Builtin("front_facing")] bool frontFacing)
    {
        const u32 TEX_BASECOLOR = 1u;
        const u32 TEX_NORMAL = 2u;
        const u32 TEX_METALLIC_ROUGHNESS = 4u;
        const u32 TEX_EMISSIVE = 8u;
        const u32 TEX_OCCLUSION = 16u;
        const u32 sampleCount = 4u; // ForwardPlusPipeline.SampleCount
        const f32 lastSkyLevel = 5.0f; // SkyPipeline.ReflectionLevels - 1
        var material = materials.Items[v.MaterialIndex];
        var flags = material.TextureFlags;
        var positionDx = dpdx(v.WorldPosition.xyz);
        var positionDy = dpdy(v.WorldPosition.xyz);

        // Derivatives first, while control flow is still uniform.
        var geometricNormal = normalize(v.WorldNormal);
        var dNdx = dpdx(geometricNormal);
        var dNdy = dpdy(geometricNormal);
        var normalVariance = dot(dNdx, dNdx) + dot(dNdy, dNdy);

        // Sampled before any branch: WGSL allows derivatives only where control flow is uniform, which a material read
        // through a varying is not. Slots without a texture hold a small default.
        var baseColorTexel = textureSample(uBaseColorTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_BASECOLOR, v.TexCoord0, v.TexCoord1));
        var normalTexel = textureSample(uNormalTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_NORMAL, v.TexCoord0, v.TexCoord1));
        var metallicRoughnessTexel = textureSample(uMetallicRoughnessTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_METALLIC_ROUGHNESS, v.TexCoord0, v.TexCoord1));
        var emissiveTexel = textureSample(uEmissiveTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_EMISSIVE, v.TexCoord0, v.TexCoord1));
        var occlusionTexel = textureSample(uOcclusionTexture, uSampler,
            ShaderCommon.UvFor(flags, TEX_OCCLUSION, v.TexCoord0, v.TexCoord1));

        var baseColor = material.BaseColorFactor;
        var pattern = SurfacePatterns.PatternAt(material.Pattern, material.PatternScale, material.Wetness, v.WorldPosition.xyz,
            geometricNormal, positionDx, positionDy, ubScene.CameraPosition - v.WorldPosition.xyz, false);
        baseColor = vec4(baseColor.rgb * pattern.Color, baseColor.a);
        if (ShaderCommon.HasTexture(flags, TEX_BASECOLOR))
        {
            baseColor = baseColor * baseColorTexel;
        }

        var alphaWidth = fwidth(baseColor.a);

        // Alpha to coverage, done by hand so the stored alpha stays 1 and keeps meaning coverage after the resolve:
        // sharpen alpha to about one pixel around the cutoff (Golus, "Anti-aliased Alpha Test"), then cover that share
        // of the samples.
        // The mask of the first n samples is 2^n - 1.
        var coverage = u32(exp2(f32(sampleCount))) - 1u;
        if (material.AlphaMode == 1u /* Mask */)
        {
            var sharpened = (baseColor.a - material.AlphaCutoff) / max(alphaWidth, 1e-4f) + 0.5f;
            var covered = round(clamp(sharpened, 0.0f, 1.0f) * f32(sampleCount));
            coverage = u32(exp2(covered)) - 1u;
            if (covered == 0.0f)
            {
                discard();
            }
        }

        var N = pattern.Normal;
        if (ShaderCommon.HasTexture(flags, TEX_NORMAL))
        {
            // Only X and Y are read (BC5 stores nothing else); Z is rebuilt from the unit length.
            var xy = normalTexel.xy * 2.0f - 1.0f;
            var z = sqrt(clamp(1.0f - dot(xy, xy), 0.0f, 1.0f));
            var tbn = mat3x3f(normalize(v.WorldTangent), normalize(v.WorldBitangent), N);
            N = normalize(tbn * vec3(xy * material.NormalScale, z));
        }

        // Only double-sided materials draw back faces; those face the other way.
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

        roughness = ShaderCommon.FilterRoughness(clamp(roughness, 0.04f, 1.0f), normalVariance);
        metallic = clamp(metallic, 0.0f, 1.0f);
        ao = clamp(ao, 0.0f, 1.0f);

        var emissive = material.EmissiveFactor;
        if (ShaderCommon.HasTexture(flags, TEX_EMISSIVE))
        {
            emissive = emissive * emissiveTexel.rgb;
        }

        if (ubScene.SurfaceView != 0u)
        {
            emissive = SurfaceDebug.Glow(ubScene.SurfaceView, visibleMeshlets.Items[v.Index >> 8], v.Index & 255u, flags,
                dot(geometricNormal, normalize(ubScene.CameraPosition - v.WorldPosition.xyz)));
            baseColor = vec4(vec3(0.0f), baseColor.a);
            metallic = 0.0f;
            roughness = 1.0f;
        }

        // Selection highlight.
        emissive = emissive + v.HighlightColor.rgb * v.HighlightColor.a;

        var P = v.WorldPosition.xyz;
        var V = normalize(ubScene.CameraPosition - P);
        // Cloth, varnish, foil, hair, skin and knit; see SurfaceLayers.
        var layered = material.Layers != 0u && ubScene.SurfaceView == 0u;
        var film = 0.0f;
        var cover = 1.0f;
        var coatNormal = geometricNormal;
        if (layered)
        {
            if (material.Iridescence > 0.0f)
            {
                film = max(material.FilmThickness + material.FilmVariation * (SurfacePatterns.Uneven(v.TexCoord0 * 9.0f) * 2.0f - 1.0f), 0.0f);
            }

            if (material.Knit > 0.0f)
            {
                cover = SurfaceLayers.KnitCover(material.Knit, v.Stretch, clamp(dot(N, V), 0.0f, 1.0f));
                baseColor = vec4(mix(material.UnderColor, baseColor.rgb, cover), baseColor.a);
            }
        }

        var strand = vec3(0.0f, 1.0f, 0.0f);
        if (material.Strands > 0.0f)
        {
            strand = normalize(v.WorldBitangent);
        }

        // Bounced light in rgb, the visible share of the sky in alpha.
        var indirectLight = textureLoad(uIndirectLight, vec2i(floor(v.Position.xy)), 0);
        if (material.AlphaMode == 2u /* Blend */)
        {
            // That was found for the opaque surface behind.
            indirectLight = vec4(0.0f, 0.0f, 0.0f, 1.0f);
        }

        var NdotV = clamp(dot(N, V), 0.0f, 1.0f);
        var reflectedShare = ShaderCommon.ReflectedShare(NdotV, roughness);
        var F0 = mix(vec3(0.04f), baseColor.rgb, metallic);
        if (material.Iridescence > 0.0f)
        {
            F0 = SurfaceLayers.Iridescent(F0, material.Iridescence, NdotV, film);
        }

        var mirrored = F0 * reflectedShare.x + reflectedShare.y;
        // What a surface mirrors can't light the matt part below; metals have none.
        var albedo = baseColor.rgb * (ao * mix(1.0f - 0.04f * reflectedShare.x - reflectedShare.y, 1.0f, metallic));
        var coat = 0.0f;
        if (layered)
        {
            var fuzz = material.Sheen * (cover * SurfaceLayers.SheenShare(NdotV, material.SheenRoughness));
            albedo = albedo * (1.0f - max(fuzz.r, max(fuzz.g, fuzz.b))) + fuzz * ao;
            coat = SurfaceLayers.CoatShare(material.Clearcoat, clamp(dot(coatNormal, V), 0.0f, 1.0f));
            albedo = albedo * (1.0f - coat);
            mirrored = mirrored * (1.0f - coat);
        }

        var reflectDir = reflect(-V, N);
        var skyReflectionRaw = textureSampleLevel(uSkyReflection, uSkySampler, reflectDir, roughness * lastSkyLevel).rgb;
        var skyDiffuseRaw = SkyDiffuseCommon.SkyDiffuse(ubSky, N);
        var envReflection = vec3(0.0f);
        var coatDir = reflect(-V, coatNormal);
        var coatReflection = vec3(0.0f);
        var envDiffuse = vec3(0.0f);
        var probeRemaining = 1.0f;
        var toCamera = length(ubScene.CameraPosition - P);
        for (var pi = 0u; pi < probesBuffer.Count && probeRemaining > 1e-4f; pi++)
        {
            var slot = ProbeCommon.ProbeSlot(probesBuffer.Order0, probesBuffer.Order1, pi);
            var probe = probesBuffer.Items[slot];
            var pw = ProbeCommon.ProbeWeight(probe, P);
            if (pw > 0.0f)
            {
                var take = min(pw, probeRemaining);
                var boxDir = ProbeCommon.BoxProjectedDirection(probe, P, reflectDir);
                var probeReflection = textureSampleLevel(uProbeReflections, uSkySampler, boxDir, slot, roughness * lastSkyLevel).rgb;
                envReflection += FogCommon.FoggedReflection(ubFog, ubSky.C0.rgb, probeReflection, P, reflectDir, toCamera,
                    ProbeCommon.BoxDistance(probe, P, reflectDir)) * take;
                envDiffuse += ProbeCommon.ProbeDiffuse(probe, N) * take;
                if (coat > 0.0f)
                {
                    coatReflection += textureSampleLevel(uProbeReflections, uSkySampler,
                        ProbeCommon.BoxProjectedDirection(probe, P, coatDir), slot, material.ClearcoatRoughness * lastSkyLevel).rgb * take;
                }

                probeRemaining = probeRemaining - take;
            }
        }

        if (coat > 0.0f && probeRemaining > 1e-4f)
        {
            coatReflection += textureSampleLevel(uSkyReflection, uSkySampler, coatDir, material.ClearcoatRoughness * lastSkyLevel).rgb * probeRemaining;
        }

        const f32 toSky = 1e5f;
        envReflection += FogCommon.FoggedReflection(ubFog, ubSky.C0.rgb, skyReflectionRaw, P, reflectDir, toCamera, toSky) *
                         probeRemaining;
        envDiffuse += skyDiffuseRaw * probeRemaining;
        // Rays that met something on the screen know what is in the way; the rest is mirrored from around the scene.
        var reflections = textureLoad(uReflections, min(vec2i(floor(v.Position.xy)), vec2i(textureDimensions(uReflections)) - 1), 0);
        var surroundings = (envReflection + ubScene.AmbientColor) *
                           ((1.0f - reflections.a) * ShaderCommon.ReflectionVisibility(NdotV, indirectLight.a, roughness));
        var skyReflection = (surroundings + reflections.rgb) * mirrored * ao + coatReflection * (coat * ao);
        var skyDiffuse = (envDiffuse + ubScene.AmbientColor) * (indirectLight.a * (1.0f - metallic));
        var color = emissive + (skyDiffuse + indirectLight.rgb) * albedo;

        var viewDepth = -(ubScene.View * vec4(P, 1.0f)).z;
        var turn = ShaderCommon.NoiseAngle(v.Position.xy);
        // A bit per light, and before them a bit per word that has any; see ClusterLightCullingShader.
        var wordCount = (ubScene.LightCount + 31u) / 32u;
        var groupCount = (wordCount + 31u) / 32u;
        var start = ShaderCommon.ClusterIndex(v.Position.xy / ubScene.ViewportSize, viewDepth,
            ubScene.ClusterCounts, ubScene.SliceNear, ubScene.SliceFar) * (groupCount + wordCount);
        var group = 0u;
        var words = clusterLights.Entries[start];
        var word = 0u;
        var bits = 0u;
        // One loop instead of one per level, so neighbouring pixels shade their next light together.
        for (var more = true; more; more = bits != 0u || words != 0u || group + 1u < groupCount)
        {
            if (bits == 0u)
            {
                if (words == 0u)
                {
                    group = group + 1u;
                    words = clusterLights.Entries[start + group];
                    continue;
                }

                word = group * 32u + firstTrailingBit(words);
                words = words & (words - 1u);
                bits = clusterLights.Entries[start + groupCount + word];
            }

            var lightIndex = word * 32u + firstTrailingBit(bits);
            bits = bits & (bits - 1u);
            var light = lightsBuffer.Lights[lightIndex];
            if (light.Type == 0u)
            {
                var L = normalize(-light.Position);
                var shadow = vec3(1.0f);
                if (lightIndex == ubShadow.LightIndex && dot(N, L) > 0.0f)
                {
                    shadow = ShadowCommon.SunShadow(ubShadow, uShadowMap, uShadowSampler, uGlassMap, uGlassSampler,
                        P, geometricNormal, L, viewDepth, turn, material.AlphaMode == 2u /* Blend */);
                }

                if (layered)
                {
                    color += SurfaceLayers.Shade(material, N, coatNormal, V, L, strand, light.Color * shadow, baseColor.rgb, metallic,
                        roughness, 0.0f, 0.0f, cover, film);
                }
                else
                {
                    color += ShaderCommon.ShadePbr(N, V, L, light.Color * shadow, baseColor.rgb, metallic, roughness);
                }

                continue;
            }

            var toLight = light.Position - P;
            var distanceSqr = dot(toLight, toLight);
            if (distanceSqr > light.Radius * light.Radius)
            {
                continue;
            }

            // Inverse square, windowed to reach zero at the radius.
            var falloff = pow(max(0.0f, 1.0f - pow(sqrt(distanceSqr) / light.Radius, 4.0f)), 2.0f);
            var toLamp = normalize(toLight);
            // No closer than a centimetre: the lit color would exceed what half floats hold.
            var radiance = light.Color * (falloff * ShaderCommon.ConeShare(light.Cone, toLamp) / max(distanceSqr, 1e-4f));
            // Light in skin and hair reaches around into the side that looks away from the lamp, which has a shadow too.
            var around = material.Subsurface * mix(1.0f, 0.0f, step(1e-4f, material.Knit));
            var reaches = dot(N, toLight) > 0.0f || around.x + material.Strands > 0.0f;
            if (light.ShadowMap != 0u && reaches)
            {
                var shadow = ShadowCommon.PointShadow(light, uLightShadows1, uLightShadows2, uLightShadows3,
                    uLightShadowSampler, P, geometricNormal, turn);
                // The border of a shadow on skin is red: that light gets the furthest below it.
                radiance = radiance * mix(vec3(shadow), vec3(sqrt(shadow)), clamp(around, vec3(0.0f), vec3(1.0f)));
            }

            var spread = light.Size / sqrt(max(distanceSqr, 1e-4f));
            if (layered)
            {
                color += SurfaceLayers.Shade(material, N, coatNormal, V, toLamp, strand, radiance, baseColor.rgb, metallic, roughness,
                    spread, light.Dullness, cover, film);
            }
            else
            {
                color += ShaderCommon.ShadeLamp(N, V, toLamp, radiance, baseColor.rgb, metallic, roughness, spread, light.Dullness);
            }

            if (material.Retroreflection > 0.0f)
            {
                color += ShaderCommon.Retroreflect(N, V, toLamp, radiance, baseColor.rgb, material.Retroreflection);
            }
        }

        if (material.AlphaMode == 2u /* Blend */)
        {
            const f32 brightest = 200.0f; // See BlendWeight.
            // What glass mirrors doesn't pass through it, however clear it is.
            var alpha = clamp(baseColor.a, 0.0f, 1.0f);
            var opacity = mix(alpha, 1.0f, clamp(max(mirrored.r, max(mirrored.g, mirrored.b)), 0.0f, 1.0f));
            color = (color * alpha + skyReflection) / max(opacity, 1e-4f);
            if (ubFog.Distance > 0.0f)
            {
                var fog = FogCommon.FogUpTo(ubFog, uFog, uSkySampler, ubSky.C0.rgb,
                    (v.Position.xy / ubScene.ViewportSize * 2.0f - 1.0f) * vec2(1.0f, -1.0f), viewDepth);
                color = color * fog.a + fog.rgb;
            }

            return new LitTarget(vec4(min(ShaderCommon.StorableLight(color), vec3(brightest)), 1.0f) * (opacity * BlendWeight(viewDepth)), opacity, coverage);
        }

        return new LitTarget(vec4(ShaderCommon.StorableLight(color + skyReflection), 1.0f), 1.0f, coverage);
    }
}
