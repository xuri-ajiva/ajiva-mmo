using Generators;
using GlmSharp;

namespace Client.Wgsl;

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
public partial class PbrMaterialShader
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

    /// <summary>
    /// The floats of <see cref="Client.Renderer.Resources.SceneVertex"/> in pairs, seven per vertex. A pixel reads three
    /// vertices, and pairs take half the loads of single floats: position and the first texture coordinate in
    /// [0] to [2].x, the second in [2].y and [3].x, the normal in [3].y and [4], the tangent in [5] and [6].
    /// </summary>
    public partial struct VerticesBuffer(
        vec2[] items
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

    /// <summary>
    /// Pixels to shade with one bucket: a tile, for every pixel whose main surface is the bucket's, or a single pixel's
    /// further surface.
    /// </summary>
    public partial struct Work(
        // Of the tile or pixel, y in the upper 16 bits.
        u32 position,
        // For a tile its bucket. For a pixel how many samples the surface covers, with the top bit set.
        u32 bucketOrCoverage,
        // For a pixel the surface's triangle.
        u32 id
    );

    public partial struct WorkBuffer(
        Work[] items
    );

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

    // From SurfaceClassifyShader: per pixel the main surface's triangle and how many samples it covers.
    [Group(0)] private readonly texture_2d<u32> uSurfaces = null!;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private WorkBuffer work;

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

    /// <summary>
    /// The weights of a triangle's corners where a pixel looks through it, perspective-correct: those that combine the
    /// corners' clip positions into a point on the ray through <paramref name="ndc"/>. Also right for corners behind
    /// the camera (Olano and Greer, "Triangle Scan Conversion using 2D Homogeneous Coordinates"). Not yet divided by
    /// their sum, whose sign tells the side.
    /// </summary>
    private static vec3 EdgeWeights(vec4 c0, vec4 c1, vec4 c2, vec2 ndc)
    {
        // Relative to the pixel, so small triangles keep their precision.
        var a = c0.xy - ndc * c0.w;
        var b = c1.xy - ndc * c1.w;
        var c = c2.xy - ndc * c2.w;
        return vec3(b.x * c.y - b.y * c.x, c.x * a.y - c.y * a.x, a.x * b.y - a.y * b.x);
    }

    private Barycentrics BarycentricsAt(vec4 c0, vec4 c1, vec4 c2, vec2 pixel)
    {
        var toNdc = vec2(2.0f, -2.0f) / ubScene.ViewportSize;
        var ndc = pixel * toNdc + vec2(-1.0f, 1.0f);
        var here = EdgeWeights(c0, c1, c2, ndc);
        var right = EdgeWeights(c0, c1, c2, ndc + vec2(toNdc.x, 0.0f));
        var below = EdgeWeights(c0, c1, c2, ndc + vec2(0.0f, toNdc.y));
        var sum = here.x + here.y + here.z;
        return new Barycentrics(here / sum, right / (right.x + right.y + right.z), below / (below.x + below.y + below.z),
            sum);
    }

    private static vec2 Blend2(vec2 a, vec2 b, vec2 c, vec3 weights)
    {
        return a * weights.x + b * weights.y + c * weights.z;
    }

    private static vec3 Blend3(vec3 a, vec3 b, vec3 c, vec3 weights)
    {
        return a * weights.x + b * weights.y + c * weights.z;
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

    private MaterialTargets ShadeTriangle(u32 index, vec4 fragCoord)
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
        var at = BarycentricsAt(viewProjection * p0, viewProjection * p1, viewProjection * p2, fragCoord.xy);
        var P = Blend3(p0.xyz, p1.xyz, p2.xyz, at.Weights);

        // Upper 3x3 of the model matrix; right for rotation and uniform scale only.
        var normalMatrix = mat3x3f(vec4(transform[0]).xyz, vec4(transform[1]).xyz, vec4(transform[2]).xyz);
        var vn0 = vertices.Items[v0 + 3u];
        var vn1 = vertices.Items[v1 + 3u];
        var vn2 = vertices.Items[v2 + 3u];
        var n0 = normalize(normalMatrix * vec3(vn0.y, vertices.Items[v0 + 4u]));
        var n1 = normalize(normalMatrix * vec3(vn1.y, vertices.Items[v1 + 4u]));
        var n2 = normalize(normalMatrix * vec3(vn2.y, vertices.Items[v2 + 4u]));
        var geometricNormal = normalize(Blend3(n0, n1, n2, at.Weights));
        var dNdx = normalize(Blend3(n0, n1, n2, at.Right)) - geometricNormal;
        var dNdy = normalize(Blend3(n0, n1, n2, at.Below)) - geometricNormal;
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
        var uv0 = Blend2(a0, a1, a2, at.Weights);
        var uv0Dx = Blend2(a0, a1, a2, at.Right - at.Weights);
        var uv0Dy = Blend2(a0, a1, a2, at.Below - at.Weights);
        var uv1 = Blend2(b0, b1, b2, at.Weights);
        var uv1Dx = Blend2(b0, b1, b2, at.Right - at.Weights);
        var uv1Dy = Blend2(b0, b1, b2, at.Below - at.Weights);

        var baseColor = material.BaseColorFactor;
        if (HasTexture(flags, TEX_BASECOLOR))
        {
            baseColor = baseColor * textureSampleGrad(uBaseColorTexture, uSampler, UvFor(flags, TEX_BASECOLOR, uv0, uv1),
                UvFor(flags, TEX_BASECOLOR, uv0Dx, uv1Dx), UvFor(flags, TEX_BASECOLOR, uv0Dy, uv1Dy));
        }

        var N = geometricNormal;
        if (HasTexture(flags, TEX_NORMAL))
        {
            // Only X and Y are read (BC5 stores nothing else); Z is rebuilt from the unit length.
            var xy = textureSampleGrad(uNormalTexture, uSampler, UvFor(flags, TEX_NORMAL, uv0, uv1),
                UvFor(flags, TEX_NORMAL, uv0Dx, uv1Dx), UvFor(flags, TEX_NORMAL, uv0Dy, uv1Dy)).xy * 2.0f - 1.0f;
            var z = sqrt(clamp(1.0f - dot(xy, xy), 0.0f, 1.0f));
            var zw0 = vertices.Items[v0 + 6u];
            var zw1 = vertices.Items[v1 + 6u];
            var zw2 = vertices.Items[v2 + 6u];
            var t0 = normalize(normalMatrix * vec3(vertices.Items[v0 + 5u], zw0.x));
            var t1 = normalize(normalMatrix * vec3(vertices.Items[v1 + 5u], zw1.x));
            var t2 = normalize(normalMatrix * vec3(vertices.Items[v2 + 5u], zw2.x));
            var tangent = Blend3(t0, t1, t2, at.Weights);
            var bitangent = Blend3(normalize(cross(n0, t0) * zw0.y), normalize(cross(n1, t1) * zw1.y),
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
        var roughness = material.RoughnessFactor;
        var ao = 1.0f;
        if (HasTexture(flags, TEX_METALLIC_ROUGHNESS))
        {
            var texel = textureSampleGrad(uMetallicRoughnessTexture, uSampler,
                UvFor(flags, TEX_METALLIC_ROUGHNESS, uv0, uv1), UvFor(flags, TEX_METALLIC_ROUGHNESS, uv0Dx, uv1Dx),
                UvFor(flags, TEX_METALLIC_ROUGHNESS, uv0Dy, uv1Dy));
            roughness = roughness * texel.g;
            metallic = metallic * texel.b;
        }

        if (HasTexture(flags, TEX_OCCLUSION))
        {
            ao = 1.0f + material.OcclusionStrength * (textureSampleGrad(uOcclusionTexture, uSampler,
                UvFor(flags, TEX_OCCLUSION, uv0, uv1), UvFor(flags, TEX_OCCLUSION, uv0Dx, uv1Dx),
                UvFor(flags, TEX_OCCLUSION, uv0Dy, uv1Dy)).r - 1.0f);
        }

        roughness = FilterRoughness(clamp(roughness, 0.04f, 1.0f), normalVariance);
        metallic = clamp(metallic, 0.0f, 1.0f);
        ao = clamp(ao, 0.0f, 1.0f);

        var color = material.EmissiveFactor;
        if (HasTexture(flags, TEX_EMISSIVE))
        {
            color = color * textureSampleGrad(uEmissiveTexture, uSampler, UvFor(flags, TEX_EMISSIVE, uv0, uv1),
                UvFor(flags, TEX_EMISSIVE, uv0Dx, uv1Dx), UvFor(flags, TEX_EMISSIVE, uv0Dy, uv1Dy)).rgb;
        }

        // Selection highlight.
        color = color + i.HighlightColor.rgb * i.HighlightColor.a;

        var V = normalize(ubScene.CameraPosition - P);
        var viewDepth = -(ubScene.View * vec4(P, 1.0f)).z;
        // A bit per light, and before them a bit per word that has any; see ClusterLightCullingShader.
        var wordCount = (ubScene.LightCount + 31u) / 32u;
        var groupCount = (wordCount + 31u) / 32u;
        var start = ClusterOf(fragCoord, P) * (groupCount + wordCount);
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
                    shadow = SunShadow(P, geometricNormal, L, viewDepth, fragCoord.xy);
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
                radiance = radiance * PointShadow(light, P, geometricNormal, NoiseAngle(fragCoord.xy));
            }

            color += Shade(N, V, normalize(toLight), radiance, baseColor.rgb, metallic, roughness);
        }

        const f32 lastSkyLevel = 5.0f; // SkyPipeline.ReflectionLevels - 1
        var reflectedShare = ReflectedShare(clamp(dot(N, V), 0.0f, 1.0f), roughness);
        var mirrored = mix(vec3(0.04f), baseColor.rgb, metallic) * reflectedShare.x + reflectedShare.y;
        // What a surface mirrors can't light the matt part below; metals have none.
        var albedo = baseColor.rgb * (ao * mix(1.0f - 0.04f * reflectedShare.x - reflectedShare.y, 1.0f, metallic));
        var skyReflection = (textureSampleLevel(uSkyReflection, uSkySampler, reflect(-V, N), roughness * lastSkyLevel).rgb +
                             ubScene.AmbientColor) * mirrored * ao;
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
        const f32 sampleCount = 4.0f; // VisibilityPipeline.SampleCount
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

        var shaded = ShadeTriangle(id - 1u, v.Position);
        var share = f32(coverage) / sampleCount;
        var worldNormal = vec4(0.0f);
        if (isMain)
        {
            worldNormal = shaded.WorldNormal;
        }

        return new MaterialTargets(shaded.DirectLight * share, shaded.Albedo * share, worldNormal,
            shaded.SkyReflection * share);
    }
}
