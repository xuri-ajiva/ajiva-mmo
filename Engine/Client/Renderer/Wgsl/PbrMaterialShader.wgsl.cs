using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Shades the visibility buffer (<see cref="VisibilityShader"/>), a bucket at a time: a draw covers the tiles that hold
/// the bucket, and the single pixels with a further surface of it (<see cref="SurfaceClassifyShader"/>). A surface's
/// triangle is fetched again, its attributes and their derivatives worked out at the pixel's centre, and the result lit
/// with its cluster's lights.
/// </summary>
/// <remarks>
/// Surfaces weigh by the samples they cover and add up by blending, so edges come out as multisampling resolves them.
/// The targets start at zero.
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
[WgslImport(typeof(VertexPairsBuffer))]
[WgslImport(typeof(LightData))]
[WgslImport(typeof(LightsBuffer))]
[WgslImport(typeof(ClusterLights))]
[WgslImport(typeof(ShadowUniforms))]
[WgslImport(typeof(FogUniforms))]
[WgslImport(typeof(SkyDiffuseUniforms))]
[WgslImport(typeof(SurfaceWork))]
[WgslImport(typeof(SurfaceWorkBuffer))]
[WgslImport(typeof(ProbeData))]
[WgslImport(typeof(ProbesBuffer))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(PatternedSurface))]
[WgslImport(typeof(SurfacePatterns))]
[WgslImport(typeof(SurfaceLayers))]
[WgslImport(typeof(SurfaceDebug))]
[WgslImport(typeof(ShadowCommon))]
[WgslImport(typeof(ProbeCommon))]
[WgslImport(typeof(FogCommon))]
public partial class PbrMaterialShader
{
    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        u32 bucketOrCoverage,
        u32 id
    );

    /// <summary>What a pixel adds up over its surfaces; alpha is the share of its samples covered.</summary>
    public partial struct MaterialTargets(
        // Everything but ambient and indirect light, which IndirectCompositeShader adds.
        vec4 directLight,
        // The share of indirect light the surface reflects; how metallic it is in alpha, which of the sky only mirrors.
        vec4 albedo,
        // Of the main surface, encoded as in the G-buffer.
        vec4 worldNormal,
        // What the surface would mirror of the sky if nothing stood in front of it; its roughness in alpha.
        vec4 skyReflection
    );

    /// <summary>A point on a triangle: the weights of its corners, and those one pixel to the right and one below.</summary>
    public partial struct Barycentrics(
        vec3 weights,
        vec3 right,
        vec3 below,
        // Positive when the triangle shows its front.
        f32 side
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer lightsBuffer;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ClusterLights clusterLights;

    [Group(0), BindingMode(BindingType.Uniform)]
    private ShadowUniforms ubShadow;

    // For the fog in front of what surfaces mirror.
    [Group(0), BindingMode(BindingType.Uniform)]
    private FogUniforms ubFog;

    [Group(0), BindingMode(BindingType.Uniform)]
    private SkyDiffuseUniforms ubSky;

    // One layer per cascade.
    [Group(0)] private readonly texture_depth_2d_array uShadowMap = null!;

    [Group(0), BindingMode(BindingType.Comparison)]
    private readonly sampler_comparison uShadowSampler = null!;

    // One layer per cascade, written by ShadowDepthShader's fragments: what glass lets through and how high it is.
    [Group(0)] private readonly texture_2d_array<f32> uGlassMap = null!;

    [Group(0), BindingMode(BindingType.Filtering)]
    private readonly sampler uGlassSampler = null!;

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

    // From SurfaceClassifyShader: per pixel the main surface's triangle and how many sixteenths it covers.
    [Group(0)] private readonly texture_2d<u32> uSurfaces = null!;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private SurfaceWorkBuffer work;

    // Local room reflection probes from ProbePipeline.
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
    private VertexPairsBuffer vertices;

    [Group(2), BindingMode(BindingType.Filtering)]
    private readonly sampler uSampler = null!;

    [Group(2)] private readonly texture_2d<f32> uBaseColorTexture = null!;
    [Group(2)] private readonly texture_2d<f32> uNormalTexture = null!;
    // glTF packing: G roughness, B metallic.
    [Group(2)] private readonly texture_2d<f32> uMetallicRoughnessTexture = null!;
    [Group(2)] private readonly texture_2d<f32> uEmissiveTexture = null!;
    // glTF packing: R occlusion. Often the same texture as uMetallicRoughnessTexture (ORM).
    [Group(2)] private readonly texture_2d<f32> uOcclusionTexture = null!;

    private Barycentrics BarycentricsAt(vec4 c0, vec4 c1, vec4 c2, vec2 pixel)
    {
        var toNdc = vec2(2.0f, -2.0f) / ubScene.ViewportSize;
        var ndc = pixel * toNdc + vec2(-1.0f, 1.0f);
        var here = ShaderCommon.EdgeWeights(c0, c1, c2, ndc);
        var right = ShaderCommon.EdgeWeights(c0, c1, c2, ndc + vec2(toNdc.x, 0.0f));
        var below = ShaderCommon.EdgeWeights(c0, c1, c2, ndc + vec2(0.0f, toNdc.y));
        var weights = ShaderCommon.CornerShares(here);
        return new Barycentrics(weights, weights + ShaderCommon.CornerSharesChange(here, right),
            weights + ShaderCommon.CornerSharesChange(here, below), here.x + here.y + here.z);
    }

    /// <summary>Where the vertices of a triangle's corners start in <see cref="vertices"/>.</summary>
    private uvec3 CornersOf(VisibleMeshlet meshlet, u32 triangle)
    {
        var corners = meshletData.Items[meshlet.FirstTriangle + triangle];
        return vec3u(meshletData.Items[meshlet.FirstVertex + (corners & 255u)],
            meshletData.Items[meshlet.FirstVertex + ((corners >> 8) & 255u)],
            meshletData.Items[meshlet.FirstVertex + ((corners >> 16) & 255u)]) * 7u;
    }

    private vec3 PositionOf(u32 vertex)
    {
        return vec3(vertices.Items[vertex], vertices.Items[vertex + 1u].x);
    }

    private vec3 NormalOf(u32 vertex)
    {
        return vec3(vertices.Items[vertex + 3u].y, vertices.Items[vertex + 4u]);
    }

    /// <param name="middle">Of what it covers in the pixel, from the pixel's own middle.</param>
    /// <param name="isMain">Whether it is the pixel's main surface, which shows its pattern in detail.</param>
    private MaterialTargets ShadeTriangle(u32 index, vec4 fragCoord, vec2 middle, bool isMain)
    {
        const u32 TEX_BASECOLOR = 1u;
        const u32 TEX_NORMAL = 2u;
        const u32 TEX_METALLIC_ROUGHNESS = 4u;
        const u32 TEX_EMISSIVE = 8u;
        const u32 TEX_OCCLUSION = 16u;
        var meshlet = visibleMeshlets.Items[index >> 8];
        var corners = CornersOf(meshlet, index & 255u);
        var v0 = corners.x;
        var v1 = corners.y;
        var v2 = corners.z;
        var i = instances.Items[meshlet.Instance];
        var material = materials.Items[i.MaterialIndex];
        var flags = material.TextureFlags;

        var transform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
        var zu0 = vertices.Items[v0 + 1u];
        var zu1 = vertices.Items[v1 + 1u];
        var zu2 = vertices.Items[v2 + 1u];
        var p0 = transform * vec4(vertices.Items[v0], zu0.x, 1.0f);
        var p1 = transform * vec4(vertices.Items[v1], zu1.x, 1.0f);
        var p2 = transform * vec4(vertices.Items[v2], zu2.x, 1.0f);
        var viewProjection = ubScene.Projection * ubScene.View;
        var at = BarycentricsAt(viewProjection * p0, viewProjection * p1, viewProjection * p2, fragCoord.xy + middle);
        var P = ShaderCommon.Blend3(p0.xyz, p1.xyz, p2.xyz, at.Weights);

        // Upper 3x3 of the model matrix; right for rotation and uniform scale only.
        var normalMatrix = mat3x3f(vec4(transform[0]).xyz, vec4(transform[1]).xyz, vec4(transform[2]).xyz);
        var vn0 = vertices.Items[v0 + 3u];
        var vn1 = vertices.Items[v1 + 3u];
        var vn2 = vertices.Items[v2 + 3u];
        var n0 = normalize(normalMatrix * vec3(vn0.y, vertices.Items[v0 + 4u]));
        var n1 = normalize(normalMatrix * vec3(vn1.y, vertices.Items[v1 + 4u]));
        var n2 = normalize(normalMatrix * vec3(vn2.y, vertices.Items[v2 + 4u]));
        var geometricNormal = normalize(ShaderCommon.Blend3(n0, n1, n2, at.Weights));
        var dNdx = normalize(ShaderCommon.Blend3(n0, n1, n2, at.Right)) - geometricNormal;
        var dNdy = normalize(ShaderCommon.Blend3(n0, n1, n2, at.Below)) - geometricNormal;
        var normalVariance = dot(dNdx, dNdx) + dot(dNdy, dNdy);

        var vu0 = vertices.Items[v0 + 2u];
        var vu1 = vertices.Items[v1 + 2u];
        var vu2 = vertices.Items[v2 + 2u];
        var a0 = vec2(zu0.y, vu0.x);
        var a1 = vec2(zu1.y, vu1.x);
        var a2 = vec2(zu2.y, vu2.x);
        var b0 = vec2(vu0.y, vn0.x);
        var b1 = vec2(vu1.y, vn1.x);
        var b2 = vec2(vu2.y, vn2.x);
        var uv0 = ShaderCommon.Blend2(a0, a1, a2, at.Weights);
        var uv0Dx = ShaderCommon.Blend2(a0, a1, a2, at.Right - at.Weights);
        var uv0Dy = ShaderCommon.Blend2(a0, a1, a2, at.Below - at.Weights);
        var uv1 = ShaderCommon.Blend2(b0, b1, b2, at.Weights);
        var uv1Dx = ShaderCommon.Blend2(b0, b1, b2, at.Right - at.Weights);
        var uv1Dy = ShaderCommon.Blend2(b0, b1, b2, at.Below - at.Weights);

        var baseColor = material.BaseColorFactor;
        if (ShaderCommon.HasTexture(flags, TEX_BASECOLOR))
        {
            baseColor = baseColor * textureSampleGrad(uBaseColorTexture, uSampler, ShaderCommon.UvFor(flags, TEX_BASECOLOR, uv0, uv1),
                ShaderCommon.UvFor(flags, TEX_BASECOLOR, uv0Dx, uv1Dx), ShaderCommon.UvFor(flags, TEX_BASECOLOR, uv0Dy, uv1Dy));
        }

        var pattern = SurfacePatterns.PatternAt(material.Pattern, material.PatternScale, material.Wetness, P, geometricNormal,
            ShaderCommon.Blend3(p0.xyz, p1.xyz, p2.xyz, at.Right - at.Weights),
            ShaderCommon.Blend3(p0.xyz, p1.xyz, p2.xyz, at.Below - at.Weights), ubScene.CameraPosition - P, !isMain);
        baseColor = vec4(baseColor.rgb * pattern.Color, baseColor.a);

        var N = pattern.Normal;
        if (ShaderCommon.HasTexture(flags, TEX_NORMAL))
        {
            // Only X and Y are read (BC5 stores nothing else); Z is rebuilt from the unit length.
            var xy = textureSampleGrad(uNormalTexture, uSampler, ShaderCommon.UvFor(flags, TEX_NORMAL, uv0, uv1),
                ShaderCommon.UvFor(flags, TEX_NORMAL, uv0Dx, uv1Dx), ShaderCommon.UvFor(flags, TEX_NORMAL, uv0Dy, uv1Dy)).xy * 2.0f - 1.0f;
            var z = sqrt(clamp(1.0f - dot(xy, xy), 0.0f, 1.0f));
            var zw0 = vertices.Items[v0 + 6u];
            var zw1 = vertices.Items[v1 + 6u];
            var zw2 = vertices.Items[v2 + 6u];
            var t0 = normalize(normalMatrix * vec3(vertices.Items[v0 + 5u], zw0.x));
            var t1 = normalize(normalMatrix * vec3(vertices.Items[v1 + 5u], zw1.x));
            var t2 = normalize(normalMatrix * vec3(vertices.Items[v2 + 5u], zw2.x));
            var tangent = ShaderCommon.Blend3(t0, t1, t2, at.Weights);
            var bitangent = ShaderCommon.Blend3(normalize(cross(n0, t0) * zw0.y), normalize(cross(n1, t1) * zw1.y),
                normalize(cross(n2, t2) * zw2.y), at.Weights);
            N = normalize(mat3x3f(normalize(tangent), normalize(bitangent), N) * vec3(xy * material.NormalScale, z));
        }

        // Only double-sided materials draw back faces; those face the other way.
        if (at.Side < 0.0f)
        {
            N = -N;
            geometricNormal = -geometricNormal;
        }

        var metallic = material.MetallicFactor;
        var roughness = material.RoughnessFactor * pattern.Roughness;
        var ao = 1.0f;
        if (ShaderCommon.HasTexture(flags, TEX_METALLIC_ROUGHNESS))
        {
            var texel = textureSampleGrad(uMetallicRoughnessTexture, uSampler,
                ShaderCommon.UvFor(flags, TEX_METALLIC_ROUGHNESS, uv0, uv1), ShaderCommon.UvFor(flags, TEX_METALLIC_ROUGHNESS, uv0Dx, uv1Dx),
                ShaderCommon.UvFor(flags, TEX_METALLIC_ROUGHNESS, uv0Dy, uv1Dy));
            roughness = roughness * texel.g;
            metallic = metallic * texel.b;
        }

        if (ShaderCommon.HasTexture(flags, TEX_OCCLUSION))
        {
            ao = 1.0f + material.OcclusionStrength * (textureSampleGrad(uOcclusionTexture, uSampler,
                ShaderCommon.UvFor(flags, TEX_OCCLUSION, uv0, uv1), ShaderCommon.UvFor(flags, TEX_OCCLUSION, uv0Dx, uv1Dx),
                ShaderCommon.UvFor(flags, TEX_OCCLUSION, uv0Dy, uv1Dy)).r - 1.0f);
        }

        roughness = ShaderCommon.FilterRoughness(clamp(roughness, 0.04f, 1.0f), normalVariance);
        metallic = clamp(metallic, 0.0f, 1.0f);
        ao = clamp(ao, 0.0f, 1.0f);

        var color = material.EmissiveFactor;
        if (ShaderCommon.HasTexture(flags, TEX_EMISSIVE))
        {
            color = color * textureSampleGrad(uEmissiveTexture, uSampler, ShaderCommon.UvFor(flags, TEX_EMISSIVE, uv0, uv1),
                ShaderCommon.UvFor(flags, TEX_EMISSIVE, uv0Dx, uv1Dx), ShaderCommon.UvFor(flags, TEX_EMISSIVE, uv0Dy, uv1Dy)).rgb;
        }

        if (ubScene.SurfaceView != 0u)
        {
            color = SurfaceDebug.Glow(ubScene.SurfaceView, meshlet, index & 255u, flags,
                dot(geometricNormal, normalize(ubScene.CameraPosition - P)));
            baseColor = vec4(vec3(0.0f), baseColor.a);
            metallic = 0.0f;
            roughness = 1.0f;
        }

        // Selection highlight.
        color = color + i.HighlightColor.rgb * i.HighlightColor.a;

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
                film = max(material.FilmThickness + material.FilmVariation * (SurfacePatterns.Uneven(uv0 * 9.0f) * 2.0f - 1.0f), 0.0f);
            }

            if (material.Knit > 0.0f)
            {
                // The size of the tangent's W: how far the surface is stretched, 1 at rest.
                var stretch = dot(at.Weights, abs(vec3(vertices.Items[v0 + 6u].y, vertices.Items[v1 + 6u].y, vertices.Items[v2 + 6u].y)));
                cover = SurfaceLayers.KnitCover(material.Knit, stretch, clamp(dot(N, V), 0.0f, 1.0f));
                baseColor = vec4(mix(material.UnderColor, baseColor.rgb, cover), baseColor.a);
            }
        }

        var strand = vec3(0.0f, 1.0f, 0.0f);
        if (material.Strands > 0.0f)
        {
            var tw0 = vertices.Items[v0 + 6u];
            var tw1 = vertices.Items[v1 + 6u];
            var tw2 = vertices.Items[v2 + 6u];
            var across = normalMatrix * ShaderCommon.Blend3(vec3(vertices.Items[v0 + 5u], tw0.x), vec3(vertices.Items[v1 + 5u], tw1.x),
                vec3(vertices.Items[v2 + 5u], tw2.x), at.Weights);
            strand = normalize(cross(N, across) * sign(tw0.y));
        }

        var viewDepth = -(ubScene.View * vec4(P, 1.0f)).z;
        var turn = ShaderCommon.NoiseAngle(fragCoord.xy);
        // A bit per light, and before them a bit per word that has any; see ClusterLightCullingShader.
        var wordCount = (ubScene.LightCount + 31u) / 32u;
        var groupCount = (wordCount + 31u) / 32u;
        var start = ShaderCommon.ClusterIndex(fragCoord.xy / ubScene.ViewportSize, viewDepth,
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
                        P, geometricNormal, L, viewDepth, turn, false);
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

        const f32 lastSkyLevel = 5.0f; // SkyPipeline.ReflectionLevels - 1
        var reflectedShare = ShaderCommon.ReflectedShare(clamp(dot(N, V), 0.0f, 1.0f), roughness);
        var F0 = mix(vec3(0.04f), baseColor.rgb, metallic);
        if (material.Iridescence > 0.0f)
        {
            F0 = SurfaceLayers.Iridescent(F0, material.Iridescence, clamp(dot(N, V), 0.0f, 1.0f), film);
        }

        var mirrored = F0 * reflectedShare.x + reflectedShare.y;
        // What a surface mirrors can't light the matt part below; metals have none.
        var albedo = baseColor.rgb * (ao * mix(1.0f - 0.04f * reflectedShare.x - reflectedShare.y, 1.0f, metallic));
        var coat = 0.0f;
        if (layered)
        {
            var fuzz = material.Sheen * (cover * SurfaceLayers.SheenShare(clamp(dot(N, V), 0.0f, 1.0f), material.SheenRoughness));
            albedo = albedo * (1.0f - max(fuzz.r, max(fuzz.g, fuzz.b))) + fuzz * ao;
            coat = SurfaceLayers.CoatShare(material.Clearcoat, clamp(dot(coatNormal, V), 0.0f, 1.0f));
            albedo = albedo * (1.0f - coat);
            mirrored = mirrored * (1.0f - coat);
        }

        var reflectDir = reflect(-V, N);
        var skyReflectionRaw = textureSampleLevel(uSkyReflection, uSkySampler, reflectDir, roughness * lastSkyLevel).rgb;
        var envReflection = vec3(0.0f);
        var coatDir = reflect(-V, coatNormal);
        var coatReflection = vec3(0.0f);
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
        var skyReflection = (envReflection + ubScene.AmbientColor) * mirrored * ao + coatReflection * (coat * ao);
        return new MaterialTargets(vec4(color, 1.0f), vec4(albedo, metallic), vec4(N * 0.5f + 0.5f, 1.0f),
            vec4(skyReflection, roughness));
    }

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 vertexIndex)
    {
        const f32 tileSize = 8.0f;
        var entry = work.Items[vertexIndex / 6u];
        var position = vec2(f32(entry.Position & 65535u), f32(entry.Position >> 16));
        // Two triangles: corners 0 1 2, 2 1 3.
        var corner = vertexIndex % 6u;
        if (corner == 3u || corner == 4u)
        {
            corner = 5u - corner;
        }
        else if (corner == 5u)
        {
            corner = 3u;
        }

        var offset = vec2(f32(corner & 1u), f32(corner >> 1));
        var pixel = (position + offset) * tileSize;
        if (entry.Id != 0u)
        {
            // One triangle around the pixel's centre that reaches no other; the second one is empty.
            pixel = position + offset * 1.25f;
            if (vertexIndex % 6u >= 3u)
            {
                pixel = position;
            }
        }

        var ndc = pixel / ubScene.ViewportSize * vec2(2.0f, -2.0f) + vec2(-1.0f, 1.0f);
        return new Varyings(vec4(ndc, 0.0f, 1.0f), entry.BucketOrCoverage, entry.Id);
    }

    [FragmentShader]
    public MaterialTargets fs_main(Varyings v)
    {
        const f32 whole = 16.0f; // Coverage is in sixteenths of a pixel.
        var id = v.Id;
        var coverage = v.BucketOrCoverage & 2147483647u;
        var isMain = id == 0u;
        if (isMain)
        {
            var main = textureLoad(uSurfaces, vec2u(v.Position.xy), 0);
            id = main.r;
            coverage = main.g;
            if (id == 0u || visibleMeshlets.Items[(id - 1u) >> 8].Bucket != v.BucketOrCoverage)
            {
                // Another bucket's draw shades it.
                return new MaterialTargets(vec4(0.0f), vec4(0.0f), vec4(0.0f), vec4(0.0f));
            }
        }

        // See SurfaceClassifyShader.PackCoverage.
        var middle = (vec2(f32((coverage >> 8) & 255u), f32((coverage >> 16) & 255u)) - 127.0f) / 254.0f;
        var shaded = ShadeTriangle(id - 1u, v.Position, middle, isMain);
        var share = f32(coverage & 255u) / whole;
        var worldNormal = vec4(0.0f);
        if (isMain)
        {
            worldNormal = shaded.WorldNormal;
        }

        return new MaterialTargets(shaded.DirectLight * share, shaded.Albedo * share, worldNormal,
            shaded.SkyReflection * share);
    }
}
