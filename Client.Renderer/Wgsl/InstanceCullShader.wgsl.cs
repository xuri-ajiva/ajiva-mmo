using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// First step of drawing a view's meshlets: leaves out instances outside the view and splits the rest into chunks of
/// up to 64 meshlets for <see cref="MeshletCullShader"/>, which handles one chunk per workgroup.
/// </summary>
/// <remarks>
/// Like every step of <see cref="Client.Renderer.Pipelines.MeshletPipeline"/>, it is dispatched 256 workgroups wide and
/// as many rows as the work needs, because a dispatch allows no more than 65535 workgroups along one axis.
/// </remarks>
[GenerateShader]
public partial class InstanceCullShader
{
    /// <summary>One view of the scene, for both culling shaders.</summary>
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

    /// <summary>Up to 64 instances of one mesh in one bucket.</summary>
    public partial struct Batch(
        // Around the mesh, in object space.
        vec3 center,
        f32 radius,
        u32 firstInstance,
        u32 instanceCount,
        u32 firstMeshlet,
        u32 meshletCount,
        // The top bit marks double-sided materials.
        u32 bucket,
        u32 padding0,
        u32 padding1,
        u32 padding2
    );

    public partial struct BatchesBuffer(
        Batch[] items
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

    /// <summary>
    /// Chunks, meshlets listed, the listed meshlets and triangles that earlier phases have drawn, then the triangles of
    /// each bucket listed since.
    /// </summary>
    public partial struct Counts(
        atomic<u32>[] items
    );

    /// <summary>Indirect dispatch arguments; only the row count (element 1) is written here.</summary>
    public partial struct DispatchArguments(
        atomic<u32>[] items
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private ViewUniforms ubView;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private BatchesBuffer batches;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private InstancesBuffer instances;

    [Group(0), BindingMode(BindingType.Storage)]
    private ChunksBuffer chunks;

    [Group(0), BindingMode(BindingType.Storage)]
    private Counts counts;

    [Group(0), BindingMode(BindingType.Storage)]
    private DispatchArguments chunkDispatch;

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

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("local_invocation_index")] u32 local)
    {
        const u32 rowLength = 256u;
        const u32 chunkSize = 64u;
        var index = group.y * rowLength + group.x;
        if (index < ubView.BatchCount)
        {
            var batch = batches.Items[index];
            if (local < batch.InstanceCount)
            {
                var instance = batch.FirstInstance + local;
                var i = instances.Items[instance];
                var transform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
                if (InView(WorldSphere(transform, batch.Center, batch.Radius)))
                {
                    var chunkCount = (batch.MeshletCount + chunkSize - 1u) / chunkSize;
                    var first = atomicAdd(ref counts.Items[0], chunkCount);
                    var end = min(first + chunkCount, ubView.ChunkCapacity);
                    for (var c = first; c < end; c++)
                    {
                        var offset = (c - first) * chunkSize;
                        chunks.Items[c] = new Chunk(instance, batch.FirstMeshlet + offset,
                            min(chunkSize, batch.MeshletCount - offset), batch.Bucket);
                    }

                    atomicMax(ref chunkDispatch.Items[1], (end + rowLength - 1u) / rowLength);
                }
            }
        }
    }
}
