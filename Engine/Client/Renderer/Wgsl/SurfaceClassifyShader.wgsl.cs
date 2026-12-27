using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// First step of shading the visibility buffer: finds the surfaces in every pixel, one workgroup per 8x8 tile. A pixel's
/// main surface, the one at its first covered sample, goes to a texture, and its bucket (pipeline and textures) is
/// listed once per tile. Edge pixels list their further surfaces one by one.
/// </summary>
/// <remarks>
/// See <see cref="VisibilityShader"/> for the ids. Shading the further surfaces apart from the main ones matters: GPUs
/// run pixels in groups, and one edge pixel shading twice would make its whole group wait.
/// </remarks>
[GenerateShader]
[WgslImport(typeof(SceneUniform))]
[WgslImport(typeof(SceneInstance))]
[WgslImport(typeof(InstancesBuffer))]
[WgslImport(typeof(VisibleMeshlet))]
[WgslImport(typeof(VisibleMeshletsBuffer))]
[WgslImport(typeof(MeshletDataBuffer))]
[WgslImport(typeof(VertexPairsBuffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(TileUniforms))]
[WgslImport(typeof(SurfaceWork))]
[WgslImport(typeof(SurfaceWorkBuffer))]
[WgslImport(typeof(ShaderCommon))]
public partial class SurfaceClassifyShader
{
    /// <summary>Where a pixel looks through a triangle.</summary>
    public partial struct Surface(
        vec3 position,
        u32 instance,
        // Of the side it shows.
        vec3 normal,
        f32 padding0
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private SceneUniform ubScene;

    [Group(0), BindingMode(BindingType.Uniform)]
    private TileUniforms ub;

    [Group(0)] private readonly texture_multisampled_2d<u32> uVisibility = null!;
    [Group(0)] private readonly texture_depth_multisampled_2d uDepth = null!;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private InstancesBuffer instances;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletDataBuffer meshletData;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private VertexPairsBuffer vertices;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer bucketSets;

    [Group(0), BindingMode(BindingType.Storage)]
    private SurfaceWorkBuffer unsorted;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer totals;

    // Per pixel the main surface's triangle and how many sixteenths it covers.
    [Group(0)] private readonly texture_storage_2d<rg32uint, write> uSurfaces = null!;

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

    private Surface SurfaceAt(u32 index, vec2 pixel)
    {
        var meshlet = visibleMeshlets.Items[index >> 8];
        var corners = CornersOf(meshlet, index & 255u);
        var i = instances.Items[meshlet.Instance];
        var transform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
        var p0 = transform * vec4(PositionOf(corners.x), 1.0f);
        var p1 = transform * vec4(PositionOf(corners.y), 1.0f);
        var p2 = transform * vec4(PositionOf(corners.z), 1.0f);
        var viewProjection = ubScene.Projection * ubScene.View;
        var ndc = pixel / ubScene.ViewportSize * vec2(2.0f, -2.0f) + vec2(-1.0f, 1.0f);
        var weights = ShaderCommon.EdgeWeights(viewProjection * p0, viewProjection * p1, viewProjection * p2, ndc);
        var shares = ShaderCommon.CornerShares(weights);
        var side = select(-1.0f, 1.0f, weights.x + weights.y + weights.z >= 0.0f);
        var normal = ShaderCommon.Blend3(NormalOf(corners.x), NormalOf(corners.y), NormalOf(corners.z), shares);
        return new Surface(ShaderCommon.Blend3(p0.xyz, p1.xyz, p2.xyz, shares), meshlet.Instance,
            normalize((transform * vec4(normal * side, 0.0f)).xyz), 0.0f);
    }

    /// <summary>
    /// Whether two triangles of a pixel are parts of one smooth surface, so that shading one of them is enough. Creases
    /// and edges in front of something else aren't, and stay antialiased.
    /// </summary>
    private bool SameSurface(Surface a, Surface b)
    {
        const f32 leastCosine = 0.99f;
        const f32 mostPixelsApart = 1.0f;
        var depth = -(ubScene.View * vec4(a.Position, 1.0f)).z;
        var pixelSize = depth * 2.0f / (vec4(ubScene.Projection[1]).y * ubScene.ViewportSize.y);
        return a.Instance == b.Instance && dot(a.Normal, b.Normal) > leastCosine &&
               abs(dot(a.Position - b.Position, a.Normal)) < pixelSize * mostPixelsApart;
    }

    private void AddWork(SurfaceWork work, u32 bucket)
    {
        var place = atomicAdd(ref totals.Items[0], 1u);
        if (place < arrayLength(ref unsorted.Items))
        {
            unsorted.Items[place] = work;
            atomicAdd(ref totals.Items[bucket + 1u], 1u);
        }
    }

    private u32 BucketOf(u32 id)
    {
        return visibleMeshlets.Items[(id - 1u) >> 8].Bucket;
    }

    /// <summary>Where a sample is from the middle of the pixel, in pixels. The four of a texel are where WebGPU has them.</summary>
    private vec2 SamplePlace(i32 at, i32 across)
    {
        var place = at / 4;
        var inTexel = vec2(-0.125f, -0.375f);
        if (at % 4 == 1)
        {
            inTexel = vec2(0.375f, -0.125f);
        }
        else if (at % 4 == 2)
        {
            inTexel = vec2(-0.375f, 0.125f);
        }
        else if (at % 4 == 3)
        {
            inTexel = vec2(0.125f, 0.375f);
        }

        var corner = vec2(f32(place % across), f32(place / across));
        return (corner + 0.5f + inTexel) / f32(across) - 0.5f;
    }

    /// <summary>
    /// Sixteenths of the pixel in 8 bits, then the middle of what is covered, 8 bits for x and y. A surface is lit there: at
    /// its border the middle of the pixel is beyond it, where a round thing has turned away from what it shows.
    /// </summary>
    private u32 PackCoverage(u32 samples, vec2 middle, i32 across)
    {
        var place = vec2(0.0f);
        if (across > 1 && samples > 0u)
        {
            place = middle / f32(samples);
        }

        var steps = vec2u(round(place * 254.0f) + 127.0f);
        var sixteenths = samples * u32(4 / (across * across));
        return sixteenths | (steps.x << 8) | (steps.y << 16);
    }

    private u32 SampleOf(uvec4 ids0, uvec4 ids1, uvec4 ids2, uvec4 ids3, i32 at)
    {
        var id = ids0[at & 3];
        if (at >= 12)
        {
            id = ids3[at & 3];
        }
        else if (at >= 8)
        {
            id = ids2[at & 3];
        }
        else if (at >= 4)
        {
            id = ids1[at & 3];
        }

        return id;
    }

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("global_invocation_id")] uvec3 pixel)
    {
        const i32 texelSamples = 4; // VisibilityPipeline.SampleCount
        const i32 mostSurfaces = 8;
        var size = textureDimensions(uSurfaces);
        if (pixel.x < size.x && pixel.y < size.y)
        {
            var across = i32(ub.TexelsAcross);
            var sampleCount = across * across * texelSamples;
            var corner = vec2i(i32(pixel.x), i32(pixel.y)) * across;
            var ids0 = vec4u(0u, 0u, 0u, 0u);
            var ids1 = vec4u(0u, 0u, 0u, 0u);
            var ids2 = vec4u(0u, 0u, 0u, 0u);
            var ids3 = vec4u(0u, 0u, 0u, 0u);
            var single = true;
            // With several texels to a pixel the nearest surface is the main one, as VisibilityResolveShader has its depth.
            var start = 0;
            var nearest = -1.0f;
            for (var s = 0; s < sampleCount; s++)
            {
                var place = s / texelSamples;
                var texel = textureLoad(uVisibility, corner + vec2i(place % across, place / across), s % texelSamples);
                var id = (texel.r << 16) | texel.g;
                if (place == 0) { ids0[s % 4] = id; }
                if (place == 1) { ids1[s % 4] = id; }
                if (place == 2) { ids2[s % 4] = id; }
                if (place == 3) { ids3[s % 4] = id; }
                single = single && id == ids0[0];
                if (across > 1)
                {
                    var depth = textureLoad(uDepth, corner + vec2i(place % across, place / across), s % texelSamples);
                    if (depth > nearest)
                    {
                        nearest = depth;
                        start = s;
                    }
                }
            }

            // The first is the main one.
            var surfaces0 = vec4u(0u, 0u, 0u, 0u);
            var surfaces1 = vec4u(0u, 0u, 0u, 0u);
            var coverages0 = vec4u(0u, 0u, 0u, 0u);
            var coverages1 = vec4u(0u, 0u, 0u, 0u);
            // Sums of where in the pixel their samples are.
            var middlesX0 = vec4(0.0f);
            var middlesY0 = vec4(0.0f);
            var middlesX1 = vec4(0.0f);
            var middlesY1 = vec4(0.0f);
            var count = 0;
            var mainSurface = new Surface(vec3(0.0f), 0u, vec3(0.0f), 0.0f);
            var latestSurface = new Surface(vec3(0.0f), 0u, vec3(0.0f), 0.0f);
            if (single)
            {
                surfaces0[0] = ids0[0];
                coverages0[0] = u32(sampleCount) * min(ids0[0], 1u);
                count = i32(min(ids0[0], 1u)); // None where nothing is.
                sampleCount = 0;
            }

            for (var s = 0; s < sampleCount; s++)
            {
                // Once per triangle, at its first sample from the start on.
                var id = SampleOf(ids0, ids1, ids2, ids3, (s + start) % sampleCount);
                var first = s;
                var covered = 0u;
                var middle = vec2(0.0f);
                for (var other = 0; other < sampleCount; other++)
                {
                    if (SampleOf(ids0, ids1, ids2, ids3, other) == id)
                    {
                        first = min(first, (other + sampleCount - start) % sampleCount);
                        covered = covered + 1u;
                        middle += SamplePlace(other, across);
                    }
                }

                if (id == 0u || first != s)
                {
                    continue;
                }

                var surface = SurfaceAt(id - 1u, vec2(f32(pixel.x), f32(pixel.y)) + 0.5f);
                if (count > 0 && SameSurface(surface, mainSurface))
                {
                    coverages0[0] = coverages0[0] + covered;
                    middlesX0[0] = middlesX0[0] + middle.x;
                    middlesY0[0] = middlesY0[0] + middle.y;
                    continue;
                }

                var intoLatest = count > 1 && SameSurface(surface, latestSurface);
                if (intoLatest || count == mostSurfaces)
                {
                    // Past the most, what is left takes the look of the last one: only hair gets there.
                    if (count > 4)
                    {
                        coverages1[count - 5] = coverages1[count - 5] + covered;
                        middlesX1[count - 5] = middlesX1[count - 5] + middle.x;
                        middlesY1[count - 5] = middlesY1[count - 5] + middle.y;
                    }
                    else
                    {
                        coverages0[count - 1] = coverages0[count - 1] + covered;
                        middlesX0[count - 1] = middlesX0[count - 1] + middle.x;
                        middlesY0[count - 1] = middlesY0[count - 1] + middle.y;
                    }

                    continue;
                }

                if (count == 0)
                {
                    mainSurface = surface;
                }

                latestSurface = surface;
                if (count >= 4)
                {
                    surfaces1[count - 4] = id;
                    coverages1[count - 4] = covered;
                    middlesX1[count - 4] = middle.x;
                    middlesY1[count - 4] = middle.y;
                }
                else
                {
                    surfaces0[count] = id;
                    coverages0[count] = covered;
                    middlesX0[count] = middle.x;
                    middlesY0[count] = middle.y;
                }

                count = count + 1;
            }

            for (var k = 0; k < 4; k++)
            {
                coverages0[k] = PackCoverage(coverages0[k], vec2(middlesX0[k], middlesY0[k]), across);
                coverages1[k] = PackCoverage(coverages1[k], vec2(middlesX1[k], middlesY1[k]), across);
            }

            textureStore(uSurfaces, pixel.xy, vec4u(surfaces0[0], coverages0[0], 0u, 0u));
            if (count > 0)
            {
                var bucket = BucketOf(surfaces0[0]);
                var word = (group.y * ub.TileCounts.x + group.x) * ub.SetLength + bucket / 32u;
                var bit = 1u << (i32)(bucket & 31u);
                if ((atomicOr(ref bucketSets.Items[word], bit) & bit) == 0u)
                {
                    AddWork(new SurfaceWork(group.x | (group.y << 16), bucket, 0u), bucket);
                }
            }

            for (var k = 1; k < count; k++)
            {
                var id = surfaces0[k & 3];
                var coverage = coverages0[k & 3];
                if (k >= 4)
                {
                    id = surfaces1[k & 3];
                    coverage = coverages1[k & 3];
                }

                AddWork(new SurfaceWork(pixel.x | (pixel.y << 16), coverage | 2147483648u, id), BucketOf(id));
            }
        }
    }
}
