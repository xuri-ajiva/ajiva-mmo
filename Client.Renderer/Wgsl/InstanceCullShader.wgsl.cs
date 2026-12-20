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
[WgslImport(typeof(ViewUniforms))]
[WgslImport(typeof(SceneInstance))]
[WgslImport(typeof(InstancesBuffer))]
[WgslImport(typeof(Chunk))]
[WgslImport(typeof(ChunksBuffer))]
[WgslImport(typeof(AtomicU32Buffer))]
public partial class InstanceCullShader
{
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

    [Group(0), BindingMode(BindingType.Uniform)]
    private ViewUniforms ubView;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private BatchesBuffer batches;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private InstancesBuffer instances;

    [Group(0), BindingMode(BindingType.Storage)]
    private ChunksBuffer chunks;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer counts;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer chunkDispatch;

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
