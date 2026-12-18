using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Second step of drawing a view's meshlets: lists those of each chunk from <see cref="InstanceCullShader"/> that are
/// in view and don't show only their back, and counts their triangles per bucket. Those last frame's depth hides are
/// set aside for <see cref="HiddenMeshletShader"/>, which looks again once this frame has a depth.
/// </summary>
[GenerateShader]
public partial class MeshletCullShader
{
    /// <summary>The layout of <see cref="InstanceCullShader.ViewUniforms"/>, whose buffer is bound here.</summary>
    public partial struct ViewUniforms(
        // World-space planes with unit normals; a point p is inside where dot(plane, (p, 1)) >= 0.
        vec4 plane0,
        vec4 plane1,
        vec4 plane2,
        vec4 plane3,
        vec4 plane4,
        vec4 plane5,
        // w 1: the eye's position. w 0: an orthographic view's direction.
        vec4 eye,
        u32 batchCount,
        u32 bucketCount,
        u32 chunkCapacity,
        u32 meshletCapacity,
        u32 triangleCapacity,
        u32 padding0,
        u32 padding1,
        u32 padding2
    );

    public partial struct Meshlet(
        vec3 center,
        f32 radius,
        // Around the triangles' normals; see MeshletBuilder.
        vec3 coneAxis,
        f32 coneCutoff,
        u32 firstVertex,
        u32 firstTriangle,
        u32 triangleCount,
        u32 padding0
    );

    public partial struct MeshletsBuffer(
        Meshlet[] items
    );

    public partial struct Instance(
        vec4 transform0,
        vec4 transform1,
        vec4 transform2,
        vec4 transform3,
        vec4 highlightColor,
        u32 materialIndex,
        u32 indexInDraw,
        u32 padding0,
        u32 padding1
    );

    public partial struct InstancesBuffer(
        Instance[] items
    );

    public partial struct Chunk(
        u32 instance,
        u32 firstMeshlet,
        u32 meshletCount,
        // The top bit marks double-sided materials.
        u32 bucket
    );

    public partial struct ChunksBuffer(
        Chunk[] items
    );

    /// <summary>A meshlet in view. Its place in the list is the upper 24 bits of the indices that draw it.</summary>
    public partial struct VisibleMeshlet(
        u32 instance,
        u32 firstVertex,
        u32 firstTriangle,
        u32 triangleCount,
        u32 bucket,
        // Where its triangles start among its bucket's.
        u32 triangleInBucket
    );

    public partial struct VisibleMeshletsBuffer(
        VisibleMeshlet[] items
    );

    /// <summary>A meshlet in the frustum that last frame's depth hides, for <see cref="HiddenMeshletShader"/>.</summary>
    public partial struct HiddenMeshlet(
        u32 instance,
        u32 meshlet,
        // The top bit marks double-sided materials.
        u32 bucket
    );

    public partial struct HiddenMeshletsBuffer(
        HiddenMeshlet[] items
    );

    /// <summary>Indirect dispatch arguments, then the number of hidden meshlets.</summary>
    public partial struct HiddenDispatch(
        atomic<u32>[] items
    );

    /// <summary>The camera a depth pyramid was made with, see <see cref="DepthPyramidReduceShader"/>.</summary>
    public partial struct Occluders(
        mat4 view,
        // x_ndc = scale.x * x_view / -z_view, the same for y; depth_ndc = depthOffset + depthFactor / -z_view.
        vec2 projectionScale,
        f32 depthOffset,
        f32 depthFactor,
        // Of the finest level, in texels; 0 when there is no pyramid and nothing counts as hidden.
        vec2 pyramidSize,
        // Of a pixel, as a share of the screen.
        vec2 pixelSize
    );

    /// <summary>See <see cref="InstanceCullShader.Counts"/>.</summary>
    public partial struct Counts(
        atomic<u32>[] items
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private ViewUniforms ubView;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ChunksBuffer chunks;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private InstancesBuffer instances;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletsBuffer meshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private VisibleMeshletsBuffer visibleMeshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private Counts counts;

    [Group(0), BindingMode(BindingType.Storage)]
    private HiddenMeshletsBuffer hiddenMeshlets;

    [Group(0), BindingMode(BindingType.Storage)]
    private HiddenDispatch hiddenDispatch;

    [Group(0), BindingMode(BindingType.Uniform)]
    private Occluders ubOccluders;

    [Group(0)] private readonly texture_2d<f32> uDepthPyramid = null!;

    /// <summary>The centre (xyz) and radius (w) of an object-space sphere in the world, at its largest scale.</summary>
    private vec4 WorldSphere(mat4 transform, vec3 center, f32 radius)
    {
        var scaleX = length(vec4(transform[0]).xyz);
        var scaleY = length(vec4(transform[1]).xyz);
        var scaleZ = length(vec4(transform[2]).xyz);
        return vec4((transform * vec4(center, 1.0f)).xyz, radius * max(max(scaleX, scaleY), scaleZ));
    }

    private bool InView(vec4 sphere)
    {
        var c = vec4(sphere.xyz, 1.0f);
        var nearest = min(min(min(dot(ubView.Plane0, c), dot(ubView.Plane1, c)),
            min(dot(ubView.Plane2, c), dot(ubView.Plane3, c))), min(dot(ubView.Plane4, c), dot(ubView.Plane5, c)));
        return nearest >= -sphere.w;
    }

    /// <summary>
    /// Whether everything in the sphere's box on screen is nearer than the sphere's nearest point. A level is picked
    /// where the box touches no more than two texels along each axis. A pixel around the box is included, because
    /// edges drawn with more samples than the pyramid reach past what it saw.
    /// </summary>
    private bool IsHidden(vec4 sphere)
    {
        var center = (ubOccluders.View * vec4(sphere.xyz, 1.0f)).xyz;
        var distance = -center.z;
        var radius = sphere.w;
        if (ubOccluders.PyramidSize.x == 0.0f || distance - radius <= 0.01f)
        {
            return false;
        }

        // The sphere's outline on the x and y axes (Mara and McGuire, "2D Polyhedral Bounds of a Clipped,
        // Perspective-Projected 3D Sphere").
        var tangentSqr = distance * distance - radius * radius;
        var vx = sqrt(center.x * center.x + tangentSqr);
        var vy = sqrt(center.y * center.y + tangentSqr);
        var left = (vx * center.x - distance * radius) / (vx * distance + center.x * radius);
        var right = (vx * center.x + distance * radius) / (vx * distance - center.x * radius);
        var bottom = (vy * center.y - distance * radius) / (vy * distance + center.y * radius);
        var top = (vy * center.y + distance * radius) / (vy * distance - center.y * radius);
        var scale = ubOccluders.ProjectionScale * 0.5f;
        var low = vec2(0.5f + left * scale.x, 0.5f - top * scale.y) - ubOccluders.PixelSize;
        var high = vec2(0.5f + right * scale.x, 0.5f - bottom * scale.y) + ubOccluders.PixelSize;
        var first = clamp(low, vec2(0.0f), vec2(1.0f)) * ubOccluders.PyramidSize;
        var last = clamp(high, vec2(0.0f), vec2(1.0f)) * ubOccluders.PyramidSize;

        var levels = textureNumLevels(uDepthPyramid);
        var extent = max(max(last.x - first.x, last.y - first.y), 1.0f);
        var level = min(u32(ceil(log2(extent))), levels - 1u);
        var texels = exp2(f32(level));
        var end = textureDimensions(uDepthPyramid, level) - 1u;
        var a = min(vec2u(first / texels), end);
        var b = min(vec2u(last / texels), end);
        var farthest = max(
            max(textureLoad(uDepthPyramid, a, level).r, textureLoad(uDepthPyramid, b, level).r),
            max(textureLoad(uDepthPyramid, vec2u(a.x, b.y), level).r, textureLoad(uDepthPyramid, vec2u(b.x, a.y), level).r));
        return ubOccluders.DepthOffset + ubOccluders.DepthFactor / (distance - radius) > farthest;
    }

    /// <summary>
    /// Whether every triangle faces away. Tested in object space, where the cone's angles hold whatever the instance's
    /// scale; facing only flips where the transform mirrors, and those are never culled.
    /// </summary>
    private bool ShowsOnlyBack(mat4 transform, Meshlet meshlet)
    {
        var x = vec4(transform[0]).xyz;
        var y = vec4(transform[1]).xyz;
        var z = vec4(transform[2]).xyz;
        var determinant = dot(x, cross(y, z));
        if (determinant <= 0.0f)
        {
            return false;
        }

        // The inverse of the upper 3x3, applied to the eye's offset or direction.
        var world = ubView.Eye.xyz - vec4(transform[3]).xyz * ubView.Eye.w;
        var eye = vec3f(dot(cross(y, z), world), dot(cross(z, x), world), dot(cross(x, y), world)) / determinant;
        if (ubView.Eye.w == 0.0f)
        {
            return dot(eye, meshlet.ConeAxis) >= meshlet.ConeCutoff * length(eye);
        }

        var toMeshlet = meshlet.Center - eye;
        return dot(toMeshlet, meshlet.ConeAxis) >= meshlet.ConeCutoff * length(toMeshlet) + meshlet.Radius;
    }

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("local_invocation_index")] u32 local)
    {
        const u32 rowLength = 256u;
        const u32 doubleSided = 2147483648u;
        const u32 firstBucketCount = 4u;
        var index = group.y * rowLength + group.x;
        if (index < min(atomicLoad(ref counts.Items[0]), ubView.ChunkCapacity))
        {
            var chunk = chunks.Items[index];
            if (local < chunk.MeshletCount)
            {
                var meshlet = meshlets.Items[chunk.FirstMeshlet + local];
                var i = instances.Items[chunk.Instance];
                var transform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
                var sphere = WorldSphere(transform, meshlet.Center, meshlet.Radius);
                if (InView(sphere) && ((chunk.Bucket & doubleSided) != 0u || !ShowsOnlyBack(transform, meshlet)))
                {
                    if (IsHidden(sphere))
                    {
                        var place = atomicAdd(ref hiddenDispatch.Items[3], 1u);
                        if (place < arrayLength(ref hiddenMeshlets.Items))
                        {
                            hiddenMeshlets.Items[place] = new HiddenMeshlet(chunk.Instance, chunk.FirstMeshlet + local,
                                chunk.Bucket);
                            atomicMax(ref hiddenDispatch.Items[1], place / (rowLength * 64u) + 1u);
                        }
                    }
                    else
                    {
                        var slot = atomicAdd(ref counts.Items[1], 1u);
                        if (slot < ubView.MeshletCapacity)
                        {
                            var bucket = chunk.Bucket & (doubleSided - 1u);
                            var triangle = atomicAdd(ref counts.Items[firstBucketCount + bucket], meshlet.TriangleCount);
                            visibleMeshlets.Items[slot] = new VisibleMeshlet(chunk.Instance, meshlet.FirstVertex,
                                meshlet.FirstTriangle, meshlet.TriangleCount, bucket, triangle);
                        }
                    }
                }
            }
        }
    }
}
