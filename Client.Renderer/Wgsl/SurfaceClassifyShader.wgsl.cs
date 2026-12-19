using Generators;
using GlmSharp;

namespace Client.Wgsl;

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
public partial class SurfaceClassifyShader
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

    public partial struct TileUniforms(
        uvec2 tileCounts,
        u32 bucketCount,
        // u32s of one tile's bucket set.
        u32 setLength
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

    /// <summary>A bit per bucket for every tile; zero before.</summary>
    public partial struct BucketSets(
        atomic<u32>[] items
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

    /// <summary>How much work was found, then per bucket how much is listed; zero before.</summary>
    public partial struct WorkTotals(
        atomic<u32>[] items
    );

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

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private InstancesBuffer instances;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletDataBuffer meshletData;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private VerticesBuffer vertices;

    [Group(0), BindingMode(BindingType.Storage)]
    private BucketSets bucketSets;

    [Group(0), BindingMode(BindingType.Storage)]
    private WorkBuffer unsorted;

    [Group(0), BindingMode(BindingType.Storage)]
    private WorkTotals totals;

    // Per pixel the main surface's triangle and how many samples it covers.
    [Group(0)] private readonly texture_storage_2d<rg32uint, write> uSurfaces = null!;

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
        var weights = EdgeWeights(viewProjection * p0, viewProjection * p1, viewProjection * p2, ndc);
        var sum = weights.x + weights.y + weights.z;
        var normal = Blend3(NormalOf(corners.x), NormalOf(corners.y), NormalOf(corners.z), weights / sum);
        return new Surface(Blend3(p0.xyz, p1.xyz, p2.xyz, weights / sum), meshlet.Instance,
            normalize((transform * vec4(normal * sign(sum), 0.0f)).xyz), 0.0f);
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

    private void AddWork(Work work, u32 bucket)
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

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("global_invocation_id")] uvec3 pixel)
    {
        const i32 sampleCount = 4; // VisibilityPipeline.SampleCount
        var size = textureDimensions(uVisibility);
        if (pixel.x < size.x && pixel.y < size.y)
        {
            var ids = vec4u(0u, 0u, 0u, 0u);
            for (var s = 0; s < sampleCount; s++)
            {
                var texel = textureLoad(uVisibility, pixel.xy, s);
                ids[s] = (texel.r << 16) | texel.g;
            }

            // The first is the main one.
            var surfaces = vec4u(0u, 0u, 0u, 0u);
            var coverages = vec4u(0u, 0u, 0u, 0u);
            var count = 0;
            var mainSurface = new Surface(vec3(0.0f), 0u, vec3(0.0f), 0.0f);
            var latestSurface = new Surface(vec3(0.0f), 0u, vec3(0.0f), 0.0f);
            for (var s = 0; s < sampleCount; s++)
            {
                // Once per triangle, at its first sample.
                var id = ids[s];
                var first = s;
                var covered = 0u;
                for (var other = 0; other < sampleCount; other++)
                {
                    if (ids[other] == id)
                    {
                        first = min(first, other);
                        covered = covered + 1u;
                    }
                }

                if (id == 0u || first != s)
                {
                    continue;
                }

                // A triangle covering every sample has nothing to be merged with.
                if (covered < u32(sampleCount))
                {
                    var surface = SurfaceAt(id - 1u, vec2(f32(pixel.x), f32(pixel.y)) + 0.5f);
                    if (count > 0 && SameSurface(surface, mainSurface))
                    {
                        coverages[0] = coverages[0] + covered;
                        continue;
                    }

                    if (count > 1 && SameSurface(surface, latestSurface))
                    {
                        coverages[count - 1] = coverages[count - 1] + covered;
                        continue;
                    }

                    if (count == 0)
                    {
                        mainSurface = surface;
                    }

                    latestSurface = surface;
                }

                surfaces[count] = id;
                coverages[count] = covered;
                count = count + 1;
            }

            textureStore(uSurfaces, pixel.xy, vec4u(surfaces[0], coverages[0], 0u, 0u));
            if (count > 0)
            {
                var bucket = BucketOf(surfaces[0]);
                var word = (group.y * ub.TileCounts.x + group.x) * ub.SetLength + bucket / 32u;
                var bit = 1u << (i32)(bucket & 31u);
                if ((atomicOr(ref bucketSets.Items[word], bit) & bit) == 0u)
                {
                    AddWork(new Work(group.x | (group.y << 16), bucket, 0u), bucket);
                }
            }

            for (var k = 1; k < count; k++)
            {
                AddWork(new Work(pixel.x | (pixel.y << 16), coverages[k] | 2147483648u, surfaces[k]), BucketOf(surfaces[k]));
            }
        }
    }
}
