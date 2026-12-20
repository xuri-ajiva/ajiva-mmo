using Generators;
using GlmSharp;

namespace Client.Wgsl;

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
/// Transparent materials are lit the same way but write to the targets of <see cref="Client.Renderer.Pipelines.WboitPipeline"/>
/// instead.
/// </summary>
/// <remarks>
/// Groups 1 and 2 must stay identical to <see cref="PbrGBufferShader"/>'s: the pipeline is built with that shader's
/// layouts, so one set of material bind groups serves both render paths.
/// </remarks>
[GenerateShader]
public partial class PbrForwardShader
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

    public partial struct PbrMaterial(
        vec4 baseColorFactor,
        f32 metallicFactor,
        f32 roughnessFactor,
        f32 occlusionStrength,
        u32 materialId,
        vec3 emissiveFactor,
        f32 normalScale,
        u32 textureFlags,
        f32 alphaCutoff,
        u32 alphaMode,
        u32 objectId
    );

    /// <summary>The layout of <see cref="Client.Renderer.Resources.SceneVertex"/>; floats, because WGSL aligns vectors.</summary>
    public partial struct Vertex(
        f32 positionX,
        f32 positionY,
        f32 positionZ,
        f32 tex0CoordX,
        f32 tex0CoordY,
        f32 tex1CoordX,
        f32 tex1CoordY,
        f32 normalX,
        f32 normalY,
        f32 normalZ,
        f32 tangentX,
        f32 tangentY,
        f32 tangentZ,
        f32 tangentW
    );

    public partial struct Instance(
        vec4 transform0,
        vec4 transform1,
        vec4 transform2,
        vec4 transform3,
        vec4 highlightColor,
        u32 materialIndex,
        // Its place among the instances of its draw, for picking.
        u32 indexInDraw,
        u32 padding0,
        u32 padding1
    );

    public partial struct MaterialsBuffer(
        PbrMaterial[] items
    );

    public partial struct InstancesBuffer(
        Instance[] items
    );

    /// <summary>The layout of <see cref="MeshletCullShader.VisibleMeshlet"/>.</summary>
    public partial struct VisibleMeshlet(
        u32 instance,
        u32 firstVertex,
        u32 firstTriangle,
        u32 triangleCount,
        u32 bucket,
        u32 triangleInBucket
    );

    public partial struct VisibleMeshletsBuffer(
        VisibleMeshlet[] items
    );

    public partial struct MeshletDataBuffer(
        u32[] items
    );

    public partial struct VerticesBuffer(
        Vertex[] items
    );

    /// <summary>The layout of <see cref="PbrDeferredLightingShader.LightData"/>, whose buffer is bound here.</summary>
    public partial struct LightData(
        vec3 position,
        // 0 = directional (position holds the direction), 1 = point
        u32 type,
        vec3 color,
        f32 radius,
        // Where the light was when its shadow map was drawn, and how far the map reaches.
        vec3 shadowOrigin,
        f32 shadowReach,
        // 1 to 3 for the cube arrays of LightShadowPipeline, 0 for none.
        u32 shadowMap,
        u32 shadowIndex,
        f32 shadowStrength,
        // How wide a texel of the map is at 1 metre.
        f32 shadowTexel
    );

    public partial struct LightsBuffer(
        LightData[] lights
    );

    /// <summary>Written by <see cref="ClusterLightCullingShader"/>: per cluster a count, then light indices.</summary>
    public partial struct ClusterLights(
        u32[] entries
    );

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
        vec4 highlightColor
    );

    /// <summary>
    /// The sun's cascades from <see cref="Client.Renderer.Shadows.ShadowCascades"/>; the shadow applies only to the
    /// light at <c>lightIndex</c>. Biases are in texels of the cascade a receiver falls in.
    /// </summary>
    public partial struct ShadowUniforms(
        mat4 cascade0,
        mat4 cascade1,
        mat4 cascade2,
        mat4 cascade3,
        vec4 splitFar,
        vec4 texelWorldSize,
        // Metres from each map's near plane to its far one.
        vec4 depthRange,
        u32 enabled,
        u32 lightIndex,
        u32 cascadeCount,
        u32 filterRadius,
        f32 depthBias,
        f32 normalOffset,
        f32 blendFraction,
        f32 inverseMapSize,
        // Of half the angle the sun spans; 0 gives every edge the same filter radius.
        f32 sunTangent,
        // Bit n is set when cascade n has glass in uGlassMap.
        u32 glassCascades,
        u32 padding0,
        u32 padding1
    );

    public partial struct LitTarget(
        // For transparent materials, the weighted sum's share: premultiplied color and opacity times the weight.
        vec4 color,
        // Only the transparent pass has a target for it.
        f32 opacity,
        [Builtin("sample_mask")] u32 coverage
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

    /// <summary>The layout of <see cref="FogScatterShader.FogUniforms"/>.</summary>
    public partial struct FogUniforms(
        vec3 cameraPosition,
        f32 density,
        vec3 forward,
        // 0 while there is no fog.
        f32 distance,
        vec3 right,
        f32 height,
        vec3 up,
        f32 inverseFalloff,
        vec3 color,
        f32 anisotropy,
        vec3 toSun,
        f32 sunStrength,
        vec3 sunColor,
        f32 lampStrength,
        vec3 ambient,
        f32 skyStrength,
        f32 startDistance,
        f32 fadeDistance,
        f32 padding0,
        f32 padding1
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer lightsBuffer;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ClusterLights clusterLights;

    // From IndirectLightPipeline, one texel per pixel: indirect light in rgb, sky visibility in alpha.
    [Group(0)] private readonly texture_2d<f32> uIndirectLight = null!;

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

    private static bool HasTexture(u32 flags, u32 textureBit)
    {
        return (flags & textureBit) != 0u;
    }

    private static vec2 UvFor(u32 flags, u32 textureBit, vec2 uv0, vec2 uv1)
    {
        if ((flags & (textureBit * 256u)) != 0u)
        {
            return uv1;
        }

        return uv0;
    }

    private f32 DistributionGGX(f32 NdotH, f32 roughness)
    {
        var a = roughness * roughness;
        var a2 = a * a;
        var denom = NdotH * NdotH * (a2 - 1.0f) + 1.0f;
        return a2 / max(3.14159265359f * denom * denom, 1e-5f);
    }

    private f32 GeometrySchlickGGX(f32 NdotX, f32 roughness)
    {
        var r = roughness + 1.0f;
        var k = r * r / 8.0f;
        return NdotX / max(NdotX * (1.0f - k) + k, 1e-5f);
    }

    private vec3 FresnelSchlick(f32 cosTheta, vec3 F0)
    {
        return F0 + (vec3(1.0f) - F0) * pow(clamp(1.0f - cosTheta, 0.0f, 1.0f), 5.0f);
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
    /// The share of light from all around that GGX reflects to the viewer: F0 times x plus y (Karis, "Physically Based
    /// Shading on Mobile", 2014).
    /// </summary>
    private vec2 ReflectedShare(f32 NdotV, f32 roughness)
    {
        var r = roughness * vec4(-1.0f, -0.0275f, -0.572f, 0.022f) + vec4(1.0f, 0.0425f, 1.04f, -0.04f);
        var a = min(r.x * r.x, exp2(-9.28f * NdotV)) * r.x + r.y;
        return vec2(-1.04f * a + r.z, 1.04f * a + r.w);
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

    /// <summary>Cook-Torrance GGX specular plus energy-conserving Lambert diffuse, for one light.</summary>
    private vec3 Shade(vec3 N, vec3 V, vec3 L, vec3 radiance, vec3 baseColor, f32 metallic, f32 roughness)
    {
        var NdotL = max(dot(N, L), 0.0f);
        if (NdotL <= 0.0f)
        {
            return vec3(0.0f);
        }

        var H = normalize(V + L);
        var NdotV = max(dot(N, V), 0.0f);
        var F = FresnelSchlick(max(dot(V, H), 0.0f), mix(vec3(0.04f), baseColor, metallic));
        var D = DistributionGGX(max(dot(N, H), 0.0f), roughness);
        var G = GeometrySchlickGGX(NdotV, roughness) * GeometrySchlickGGX(NdotL, roughness);
        var specular = D * G * F / (4.0f * NdotV * NdotL + 1e-5f);
        var kD = (vec3(1.0f) - F) * (1.0f - metallic);
        return (kD * baseColor / 3.14159265359f + specular) * radiance * NdotL;
    }

    /// <summary>
    /// Geometric specular anti-aliasing (Tokuyoshi and Kaplanyan, in Filament's form): where the normal turns quickly
    /// across a pixel, widen the highlight so it covers the pixel instead of sparkling between frames.
    /// </summary>
    /// <param name="normalVariance">The normal's screen-space variance, from its derivatives.</param>
    private f32 FilterRoughness(f32 perceptualRoughness, f32 normalVariance)
    {
        const f32 strength = 0.15f;
        const f32 limit = 0.2f;
        var roughness = perceptualRoughness * perceptualRoughness;
        var kernel = min(2.0f * strength * normalVariance, limit);
        return sqrt(sqrt(clamp(roughness * roughness + kernel, 0.0f, 1.0f)));
    }

    private u32 ClusterOf(vec4 fragCoord, vec3 worldPosition)
    {
        var counts = ubScene.ClusterCounts;
        // Fragment y grows downwards; cluster tiles count from the bottom like NDC.
        var tile = vec2u(clamp(
            vec2(fragCoord.x / ubScene.ViewportSize.x, 1.0f - fragCoord.y / ubScene.ViewportSize.y) *
            vec2(f32(counts.x), f32(counts.y)), vec2(0.0f), vec2(f32(counts.x - 1u), f32(counts.y - 1u))));
        var depth = -(ubScene.View * vec4(worldPosition, 1.0f)).z;
        var slices = f32(counts.z);
        var slice = u32(clamp(floor(log2(max(depth, 1e-4f) / ubScene.SliceNear) /
                                    log2(ubScene.SliceFar / ubScene.SliceNear) * slices), 0.0f, slices - 1.0f));
        return (slice * counts.y + tile.y) * counts.x + tile.x;
    }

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
            i.HighlightColor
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

    private mat4 CascadeMatrix(u32 cascade)
    {
        if (cascade == 0u)
        {
            return ubShadow.Cascade0;
        }

        if (cascade == 1u)
        {
            return ubShadow.Cascade1;
        }

        if (cascade == 2u)
        {
            return ubShadow.Cascade2;
        }

        return ubShadow.Cascade3;
    }

    /// <summary>Picks component <paramref name="cascade"/> of a per-cascade vector.</summary>
    private static f32 ForCascade(vec4 values, u32 cascade)
    {
        if (cascade == 0u)
        {
            return values.x;
        }

        if (cascade == 1u)
        {
            return values.y;
        }

        if (cascade == 2u)
        {
            return values.z;
        }

        return values.w;
    }

    /// <summary>
    /// An angle that looks random from pixel to pixel, to turn sample patterns by: interleaved gradient noise (Jimenez,
    /// "Next Generation Post Processing in Call of Duty: Advanced Warfare").
    /// </summary>
    private f32 NoiseAngle(vec2 pixel)
    {
        return 6.28318530718f * fract(52.9829189f * fract(dot(pixel, vec2(0.06711056f, 0.00583715f))));
    }

    /// <summary>
    /// The share of the sun's light that reaches <paramref name="P"/> in one cascade, per color. The receiver moves
    /// toward the light and, the more the light grazes it, along its normal, both in texels of the cascade, against acne.
    /// </summary>
    /// <remarks>
    /// The further a caster is, the softer its edge (Fernando, "Percentage-Closer Soft Shadows"): the casters around the
    /// receiver are averaged first, and their distance sets the radius of the filter.
    /// </remarks>
    /// <param name="turn">Turns the sample pattern, differently for each pixel.</param>
    private vec3 SampleCascade(u32 cascade, vec3 P, vec3 geometricNormal, vec3 L, f32 turn)
    {
        // Each sample lies this much further around the centre than the last (Vogel's spiral).
        const f32 goldenAngle = 2.39996323f;
        const f32 widest = 24.0f; // Texels; wider needs more samples than it is worth.
        const f32 steepest = 2.0f;
        const f32 searchCount = 16.0f;
        var texel = ForCascade(ubShadow.TexelWorldSize, cascade);
        var range = ForCascade(ubShadow.DepthRange, cascade);
        var cosine = clamp(dot(geometricNormal, L), 0.0f, 1.0f);
        var sine = sqrt(1.0f - cosine * cosine);
        var receiver = P + geometricNormal * (ubShadow.NormalOffset * texel * sine) + L * (ubShadow.DepthBias * texel);
        // Orthographic, so w is 1.
        var clip = CascadeMatrix(cascade) * vec4(receiver, 1.0f);
        var uv = clip.xy * vec2(0.5f, -0.5f) + 0.5f;
        var depth = min(clip.z, 1.0f);

        // How the depth of the receiver's plane changes over the map, so that samples away from its centre compare
        // against the plane there. In metres per metre first: the normal in the light's view, whose z faces the light.
        var width = texel / ubShadow.InverseMapSize;
        var lightNormal = (CascadeMatrix(cascade) * vec4(geometricNormal, 0.0f)).xyz * vec3(width * 0.5f, width * 0.5f, -range);
        var slope = lightNormal.xy / max(lightNormal.z, 1e-3f);
        slope = slope * min(1.0f, steepest / max(length(slope), 1e-4f));
        var depthPerUv = slope * vec2(1.0f, -1.0f) * (width / range);

        var radius = f32(ubShadow.FilterRadius) + 0.5f;
        var reached = 1.0f;
        if (ubShadow.SunTangent > 0.0f)
        {
            var search = clamp(ubShadow.SunTangent * depth * range / texel, radius, widest);
            var size = i32(round(1.0f / ubShadow.InverseMapSize));
            var distanceSum = 0.0f;
            var blockers = 0.0f;
            for (var i = 0.5f; i < searchCount; i += 1.0f)
            {
                var angle = i * goldenAngle + turn;
                var offset = vec2(cos(angle), sin(angle)) * (i / searchCount * search * ubShadow.InverseMapSize);
                var at = clamp(vec2i(floor((uv + offset) * f32(size))), vec2i(0), vec2i(size - 1));
                var centre = (vec2f(at) + 0.5f) * ubShadow.InverseMapSize;
                var above = depth + dot(depthPerUv, centre - uv) - textureLoad(uShadowMap, at, cascade, 0);
                if (above > 0.0f)
                {
                    distanceSum += above;
                    blockers += 1.0f;
                }
            }

            if (blockers == searchCount)
            {
                return vec3(0.0f);
            }

            reached = 1.0f - min(blockers, 1.0f);
            radius = clamp(ubShadow.SunTangent * distanceSum / max(blockers, 1.0f) * range / texel, radius, widest);
        }
        else
        {
            reached = 0.0f;
        }

        if (reached == 0.0f)
        {
            var count = floor(clamp(radius * 5.0f, 9.0f, 40.0f));
            var sum = 0.0f;
            for (var i = 0.5f; i < count; i += 1.0f)
            {
                var angle = i * goldenAngle + turn;
                var offset = vec2(cos(angle), sin(angle)) * (sqrt(i / count) * radius * ubShadow.InverseMapSize);
                sum += textureSampleCompareLevel(uShadowMap, uShadowSampler, uv + offset, cascade, depth + dot(depthPerUv, offset));
            }

            reached = sum / count;
        }

        var light = vec3(reached);
        if (reached > 0.0f && (ubShadow.GlassCascades & (1u << (i32)cascade)) != 0u)
        {
            // Alpha is how far the glass nearest to the sun is above the map's far end. The bias keeps glass from
            // tinting itself: its own texels are twice as wide, and the height is a 16-bit float.
            const f32 glassSearchCount = 8.0f;
            const f32 glassCount = 12.0f;
            var height = 1.0f - depth;
            var lowest = height * 1.001f + texel * 2.0f * (1.0f + length(slope)) / range;
            var highest = 0.0f;
            // Everything the search finds; where that is all the same there is no edge to soften.
            var least = vec4(1.0f);
            var most = vec4(0.0f);
            var search = clamp(ubShadow.SunTangent * depth * range / texel, radius, widest);
            for (var i = 0.5f; i < glassSearchCount; i += 1.0f)
            {
                var angle = i * goldenAngle + turn;
                var offset = vec2(cos(angle), sin(angle)) * (i / glassSearchCount * search * ubShadow.InverseMapSize);
                var glass = textureSampleLevel(uGlassMap, uGlassSampler, uv + offset, cascade, 0.0f);
                highest = max(highest, glass.a);
                least = min(least, glass);
                most = max(most, glass);
            }

            if (least.a > lowest && length(most.rgb - least.rgb) < 0.004f)
            {
                light = light * most.rgb;
            }
            else if (highest > lowest)
            {
                var glassRadius = clamp(ubShadow.SunTangent * (highest - height) * range / texel, 2.0f, widest);
                var tint = vec3(0.0f);
                for (var i = 0.5f; i < glassCount; i += 1.0f)
                {
                    var angle = i * goldenAngle + turn;
                    var offset = vec2(cos(angle), sin(angle)) * (sqrt(i / glassCount) * glassRadius * ubShadow.InverseMapSize);
                    var glass = textureSampleLevel(uGlassMap, uGlassSampler, uv + offset, cascade, 0.0f);
                    if (glass.a > lowest)
                    {
                        tint = tint + glass.rgb;
                        continue;
                    }

                    tint = tint + vec3(1.0f);
                }

                light = light * tint / glassCount;
            }
        }

        return light;
    }

    /// <summary>
    /// The share of the sun's light reaching <paramref name="P"/>: from the first cascade whose slice holds the
    /// view depth, faded into the next cascade (or into full light after the last) over the end of its slice.
    /// </summary>
    private vec3 SunShadow(vec3 P, vec3 geometricNormal, vec3 L, f32 viewDepth, vec2 pixel)
    {
        var count = ubShadow.CascadeCount;
        if (ubShadow.Enabled == 0u)
        {
            return vec3(1.0f);
        }

        var cascade = count;
        for (var c = 0u; c < count; c++)
        {
            if (cascade == count && viewDepth < ForCascade(ubShadow.SplitFar, c))
            {
                cascade = c;
            }
        }

        if (cascade == count)
        {
            return vec3(1.0f);
        }

        var sliceStart = 0.0f;
        if (cascade > 0u)
        {
            sliceStart = ForCascade(ubShadow.SplitFar, cascade - 1u);
        }

        var turn = NoiseAngle(pixel);
        var sliceEnd = ForCascade(ubShadow.SplitFar, cascade);
        var shadow = SampleCascade(cascade, P, geometricNormal, L, turn);
        var fade = (sliceEnd - viewDepth) / max((sliceEnd - sliceStart) * ubShadow.BlendFraction, 1e-4f);
        if (fade < 1.0f)
        {
            var next = vec3(1.0f);
            if (cascade + 1u < count)
            {
                next = SampleCascade(cascade + 1u, P, geometricNormal, L, turn);
            }

            shadow = mix(next, shadow, clamp(fade, 0.0f, 1.0f));
        }

        return shadow;
    }

    /// <summary>The share of a point light that reaches a point past whatever its shadow map holds.</summary>
    private f32 PointShadow(LightData light, vec3 P, vec3 geometricNormal, f32 turn)
    {
        const f32 near = 0.05f; // LightShadowPipeline.Near
        // In texels. The normal offset covers the blur and the width of the hardware filter on steep surfaces.
        const f32 normalOffset = 3.0f;
        const f32 depthBias = 1.0f;
        const f32 blur = 1.5f;
        const u32 taps = 4u;
        var fromLight = P - light.ShadowOrigin;
        var texel = light.ShadowTexel * max(abs(fromLight.x), max(abs(fromLight.y), abs(fromLight.z)));
        var cosine = clamp(-dot(normalize(fromLight), geometricNormal), 0.0f, 1.0f);
        fromLight += geometricNormal * (texel * normalOffset * sqrt(1.0f - cosine * cosine));
        var side = vec3(1.0f, 0.0f, 0.0f);
        if (abs(fromLight.x) > abs(fromLight.y))
        {
            side = vec3(0.0f, 1.0f, 0.0f);
        }

        var tangent = normalize(cross(side, fromLight));
        var bitangent = normalize(cross(fromLight, tangent));
        var lit = 0.0f;
        for (var i = 0u; i < taps; i++)
        {
            var angle = turn + 1.57079632679f * f32(i);
            var toTap = fromLight + (tangent * cos(angle) + bitangent * sin(angle)) * (texel * blur);
            // A cube face measures depth along its axis.
            var distance = max(abs(toTap.x), max(abs(toTap.y), abs(toTap.z))) - texel * depthBias;
            // 0 past the reach, which passes where the map is empty.
            var depth = max(near * (light.ShadowReach / max(distance, near) - 1.0f) / (light.ShadowReach - near), 0.0f);
            if (light.ShadowMap == 1u)
            {
                lit += textureSampleCompareLevel(uLightShadows1, uLightShadowSampler, toTap, light.ShadowIndex, depth);
            }
            else if (light.ShadowMap == 2u)
            {
                lit += textureSampleCompareLevel(uLightShadows2, uLightShadowSampler, toTap, light.ShadowIndex, depth);
            }
            else
            {
                lit += textureSampleCompareLevel(uLightShadows3, uLightShadowSampler, toTap, light.ShadowIndex, depth);
            }
        }

        return mix(1.0f, lit / f32(taps), light.ShadowStrength);
    }

    /// <summary>
    /// The fog up to a view depth: its light in rgb, how much gets through in alpha. Past the grid it has an exact
    /// solution, because neither shadows nor lamps count there.
    /// </summary>
    private vec4 FogUpTo(vec2 ndc, f32 viewDepth)
    {
        // The inverse of FogScatterShader.DepthAt. A cell holds the fog up to its far end.
        const f32 growth = 5.0f;
        var share = log2(min(viewDepth / ubFog.Distance, 1.0f) * (exp2(growth) - 1.0f) + 1.0f) / growth;
        var size = textureDimensions(uFog);
        var fog = textureSampleLevel(uFog, uSkySampler,
            vec3(ndc * vec2(0.5f, -0.5f) + 0.5f, share - 0.5f / f32(size.z)), 0.0f);
        if (viewDepth <= ubFog.Distance)
        {
            return fog;
        }

        var ray = ubFog.Forward + ubFog.Right * ndc.x + ubFog.Up * ndc.y;
        var stretch = length(ray);
        var direction = ray / stretch;
        var endDistance = viewDepth * stretch;
        var startDistance = max(ubFog.Distance * stretch, ubFog.StartDistance);
        if (endDistance <= startDistance)
        {
            return fog;
        }

        var startHeight = ubFog.CameraPosition.y + direction.y * startDistance;
        var density = ubFog.Density * exp(min((ubFog.Height - startHeight) * ubFog.InverseFalloff, 4.0f));
        // The density along the ray is density * exp(-thinning * distance).
        var thinning = direction.y * ubFog.InverseFalloff;
        var distance = endDistance - startDistance;
        var depth = density * distance;
        if (abs(thinning * distance) > 1e-3f)
        {
            depth = density * (1.0f - exp(clamp(-thinning * distance, -60.0f, 60.0f))) / thinning;
        }

        var rampEnd = ubFog.StartDistance + ubFog.FadeDistance;
        if (startDistance < rampEnd && ubFog.FadeDistance > 0.0f)
        {
            var rampStop = min(endDistance, rampEnd);
            var rampSpan = rampStop - startDistance;
            var rampDepth = density * rampSpan;
            if (abs(thinning * rampSpan) > 1e-3f)
            {
                rampDepth = density * (1.0f - exp(clamp(-thinning * rampSpan, -60.0f, 60.0f))) / thinning;
            }

            var avgWeight = ((startDistance + rampStop) * 0.5f - ubFog.StartDistance) / ubFog.FadeDistance;
            depth = depth - rampDepth * (1.0f - avgWeight);
        }

        var through = exp(-min(depth, 60.0f));
        var g = ubFog.Anisotropy;
        var phase = (1.0f - g * g) / (12.56637061436f * pow(1.0f + g * g - 2.0f * g * dot(direction, ubFog.ToSun), 1.5f));
        var light = ((ubSky.C0.rgb + ubFog.Ambient) * ubFog.SkyStrength +
                     ubFog.SunColor * (phase * ubFog.SunStrength)) * ubFog.Color;
        return vec4(fog.rgb + light * (fog.a * (1.0f - through)), fog.a * through);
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

        // Derivatives first, while control flow is still uniform.
        var geometricNormal = normalize(v.WorldNormal);
        var dNdx = dpdx(geometricNormal);
        var dNdy = dpdy(geometricNormal);
        var normalVariance = dot(dNdx, dNdx) + dot(dNdy, dNdy);

        // Sampled before any branch: WGSL allows derivatives only where control flow is uniform, which a material read
        // through a varying is not. Slots without a texture hold a small default.
        var baseColorTexel = textureSample(uBaseColorTexture, uSampler,
            UvFor(flags, TEX_BASECOLOR, v.TexCoord0, v.TexCoord1));
        var normalTexel = textureSample(uNormalTexture, uSampler,
            UvFor(flags, TEX_NORMAL, v.TexCoord0, v.TexCoord1));
        var metallicRoughnessTexel = textureSample(uMetallicRoughnessTexture, uSampler,
            UvFor(flags, TEX_METALLIC_ROUGHNESS, v.TexCoord0, v.TexCoord1));
        var emissiveTexel = textureSample(uEmissiveTexture, uSampler,
            UvFor(flags, TEX_EMISSIVE, v.TexCoord0, v.TexCoord1));
        var occlusionTexel = textureSample(uOcclusionTexture, uSampler,
            UvFor(flags, TEX_OCCLUSION, v.TexCoord0, v.TexCoord1));

        var baseColor = material.BaseColorFactor;
        if (HasTexture(flags, TEX_BASECOLOR))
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

        var N = geometricNormal;
        if (HasTexture(flags, TEX_NORMAL))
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
        var roughness = material.RoughnessFactor;
        var ao = 1.0f;
        if (HasTexture(flags, TEX_METALLIC_ROUGHNESS))
        {
            roughness = roughness * metallicRoughnessTexel.g;
            metallic = metallic * metallicRoughnessTexel.b;
        }

        if (HasTexture(flags, TEX_OCCLUSION))
        {
            ao = 1.0f + material.OcclusionStrength * (occlusionTexel.r - 1.0f);
        }

        roughness = FilterRoughness(clamp(roughness, 0.04f, 1.0f), normalVariance);
        metallic = clamp(metallic, 0.0f, 1.0f);
        ao = clamp(ao, 0.0f, 1.0f);

        var emissive = material.EmissiveFactor;
        if (HasTexture(flags, TEX_EMISSIVE))
        {
            emissive = emissive * emissiveTexel.rgb;
        }

        // Selection highlight.
        emissive = emissive + v.HighlightColor.rgb * v.HighlightColor.a;

        var P = v.WorldPosition.xyz;
        var V = normalize(ubScene.CameraPosition - P);
        // Bounced light in rgb, the visible share of the sky in alpha.
        var indirectLight = textureLoad(uIndirectLight, vec2i(floor(v.Position.xy)), 0);
        if (material.AlphaMode == 2u /* Blend */)
        {
            // That was found for the opaque surface behind.
            indirectLight = vec4(0.0f, 0.0f, 0.0f, 1.0f);
        }

        var NdotV = clamp(dot(N, V), 0.0f, 1.0f);
        var reflectedShare = ReflectedShare(NdotV, roughness);
        var mirrored = mix(vec3(0.04f), baseColor.rgb, metallic) * reflectedShare.x + reflectedShare.y;
        // What a surface mirrors can't light the matt part below; metals have none.
        var albedo = baseColor.rgb * (ao * mix(1.0f - 0.04f * reflectedShare.x - reflectedShare.y, 1.0f, metallic));
        var skyReflection = (textureSampleLevel(uSkyReflection, uSkySampler, reflect(-V, N), roughness * lastSkyLevel).rgb +
                             ubScene.AmbientColor) *
                            mirrored * (ao * ReflectionVisibility(NdotV, indirectLight.a, roughness));
        var skyDiffuse = (SkyDiffuse(N) + ubScene.AmbientColor) * (indirectLight.a * (1.0f - metallic));
        var color = emissive + (skyDiffuse + indirectLight.rgb) * albedo;

        var viewDepth = -(ubScene.View * vec4(P, 1.0f)).z;
        // A bit per light, and before them a bit per word that has any; see ClusterLightCullingShader.
        var wordCount = (ubScene.LightCount + 31u) / 32u;
        var groupCount = (wordCount + 31u) / 32u;
        var start = ClusterOf(v.Position, P) * (groupCount + wordCount);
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
                    shadow = SunShadow(P, geometricNormal, L, viewDepth, v.Position.xy);
                }

                color += Shade(N, V, L, light.Color * shadow, baseColor.rgb, metallic, roughness);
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
            // No closer than a centimetre: the lit color would exceed what half floats hold.
            var radiance = light.Color * (falloff / max(distanceSqr, 1e-4f));
            if (light.ShadowMap != 0u && dot(N, toLight) > 0.0f)
            {
                radiance = radiance * PointShadow(light, P, geometricNormal, NoiseAngle(v.Position.xy));
            }

            color += Shade(N, V, normalize(toLight), radiance, baseColor.rgb, metallic, roughness);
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
                var fog = FogUpTo((v.Position.xy / ubScene.ViewportSize * 2.0f - 1.0f) * vec2(1.0f, -1.0f), viewDepth);
                color = color * fog.a + fog.rgb;
            }

            return new LitTarget(vec4(min(color, vec3(brightest)), 1.0f) * (opacity * BlendWeight(viewDepth)), opacity, coverage);
        }

        return new LitTarget(vec4(color + skyReflection, 1.0f), 1.0f, coverage);
    }
}
