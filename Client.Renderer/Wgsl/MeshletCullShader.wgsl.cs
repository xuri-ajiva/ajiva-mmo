using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Second step of drawing a view's meshlets: lists those of each chunk from <see cref="InstanceCullShader"/> that are
/// in view and don't show only their back, and counts their triangles per bucket.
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

    /// <summary>Whether a sphere in object space may be in view. A scaled sphere is tested at its largest scale.</summary>
    private bool SphereInView(mat4 transform, vec3 center, f32 radius)
    {
        var c = vec4((transform * vec4(center, 1.0f)).xyz, 1.0f);
        var scaleX = length(vec4(transform[0]).xyz);
        var scaleY = length(vec4(transform[1]).xyz);
        var scaleZ = length(vec4(transform[2]).xyz);
        var nearest = min(min(min(dot(ubView.Plane0, c), dot(ubView.Plane1, c)),
            min(dot(ubView.Plane2, c), dot(ubView.Plane3, c))), min(dot(ubView.Plane4, c), dot(ubView.Plane5, c)));
        return nearest >= -radius * max(max(scaleX, scaleY), scaleZ);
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
                if (SphereInView(transform, meshlet.Center, meshlet.Radius) &&
                    ((chunk.Bucket & doubleSided) != 0u || !ShowsOnlyBack(transform, meshlet)))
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
