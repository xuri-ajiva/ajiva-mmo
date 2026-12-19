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
        f32 radius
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
        u32 enabled,
        u32 lightIndex,
        u32 cascadeCount,
        u32 filterRadius,
        f32 depthBias,
        f32 normalOffset,
        f32 blendFraction,
        f32 inverseMapSize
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

    [Group(0), BindingMode(BindingType.Uniform)]
    private ShadowUniforms ubShadow;

    // One layer per cascade.
    [Group(0)] private readonly texture_depth_2d_array uShadowMap = null!;

    [Group(0), BindingMode(BindingType.Comparison)]
    private readonly sampler_comparison uShadowSampler = null!;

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
    /// The share of light reaching <paramref name="P"/> in one cascade, PCF-filtered. The receiver moves toward the
    /// light and, the more the light grazes it, along its normal, both in texels of the cascade, against acne.
    /// </summary>
    private f32 SampleCascade(u32 cascade, vec3 P, vec3 geometricNormal, vec3 L)
    {
        var texel = ForCascade(ubShadow.TexelWorldSize, cascade);
        var cosine = clamp(dot(geometricNormal, L), 0.0f, 1.0f);
        var sine = sqrt(1.0f - cosine * cosine);
        var receiver = P + geometricNormal * (ubShadow.NormalOffset * texel * sine) + L * (ubShadow.DepthBias * texel);
        // Orthographic, so w is 1.
        var clip = CascadeMatrix(cascade) * vec4(receiver, 1.0f);
        var uv = clip.xy * vec2(0.5f, -0.5f) + 0.5f;
        var depth = min(clip.z, 1.0f);

        var radius = i32(ubShadow.FilterRadius);
        var sum = 0.0f;
        for (var y = -radius; y <= radius; y++)
        {
            for (var x = -radius; x <= radius; x++)
            {
                var offset = vec2f(f32(x), f32(y)) * ubShadow.InverseMapSize;
                sum += textureSampleCompareLevel(uShadowMap, uShadowSampler, uv + offset, cascade, depth);
            }
        }

        var side = f32(2 * radius + 1);
        return sum / (side * side);
    }

    /// <summary>
    /// The share of the sun's light reaching <paramref name="P"/>: from the first cascade whose slice holds the
    /// view depth, faded into the next cascade (or into full light after the last) over the end of its slice.
    /// </summary>
    private f32 SunShadow(vec3 P, vec3 geometricNormal, vec3 L, f32 viewDepth)
    {
        var count = ubShadow.CascadeCount;
        if (ubShadow.Enabled == 0u)
        {
            return 1.0f;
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
            return 1.0f;
        }

        var sliceStart = 0.0f;
        if (cascade > 0u)
        {
            sliceStart = ForCascade(ubShadow.SplitFar, cascade - 1u);
        }

        var sliceEnd = ForCascade(ubShadow.SplitFar, cascade);
        var shadow = SampleCascade(cascade, P, geometricNormal, L);
        var fade = (sliceEnd - viewDepth) / max((sliceEnd - sliceStart) * ubShadow.BlendFraction, 1e-4f);
        if (fade < 1.0f)
        {
            var next = 1.0f;
            if (cascade + 1u < count)
            {
                next = SampleCascade(cascade + 1u, P, geometricNormal, L);
            }

            shadow = mix(next, shadow, clamp(fade, 0.0f, 1.0f));
        }

        return shadow;
    }

    [FragmentShader]
    public LitTarget fs_main(Varyings v, [Builtin("front_facing")] bool frontFacing)
    {
        const u32 TEX_BASECOLOR = 1u;
        const u32 TEX_NORMAL = 2u;
        const u32 TEX_METALLIC_ROUGHNESS = 4u;
        const u32 TEX_EMISSIVE = 8u;
        const u32 TEX_OCCLUSION = 16u;
        const u32 clusterStride = 64u;
        const u32 sampleCount = 4u; // ForwardPlusPipeline.SampleCount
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
        // PROTOTYPE: one constant ambient light from every direction, through the sky share the bitmask pass found.
        // A real version samples image-based lighting there.
        var indirectLight = textureLoad(uIndirectLight, vec2i(floor(v.Position.xy)), 0);
        if (material.AlphaMode == 2u /* Blend */)
        {
            // That was found for the opaque surface behind.
            indirectLight = vec4(0.0f, 0.0f, 0.0f, 1.0f);
        }

        var color = emissive + (ubScene.AmbientColor * indirectLight.a + indirectLight.rgb) * baseColor.rgb * ao;

        var viewDepth = -(ubScene.View * vec4(P, 1.0f)).z;
        var start = ClusterOf(v.Position, P) * clusterStride;
        var count = clusterLights.Entries[start];
        for (var k = 0u; k < count; k++)
        {
            var lightIndex = clusterLights.Entries[start + 1u + k];
            var light = lightsBuffer.Lights[lightIndex];
            if (light.Type == 0u)
            {
                var L = normalize(-light.Position);
                var shadow = 1.0f;
                if (lightIndex == ubShadow.LightIndex)
                {
                    shadow = SunShadow(P, geometricNormal, L, viewDepth);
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
            var radiance = light.Color * (falloff / max(distanceSqr, 1e-5f));
            color += Shade(N, V, normalize(toLight), radiance, baseColor.rgb, metallic, roughness);
        }

        if (material.AlphaMode == 2u /* Blend */)
        {
            const f32 brightest = 200.0f; // See BlendWeight.
            var opacity = clamp(baseColor.a, 0.0f, 1.0f);
            return new LitTarget(vec4(min(color, vec3(brightest)), 1.0f) * (opacity * BlendWeight(viewDepth)), opacity, coverage);
        }

        return new LitTarget(vec4(color, 1.0f), 1.0f, coverage);
    }
}
