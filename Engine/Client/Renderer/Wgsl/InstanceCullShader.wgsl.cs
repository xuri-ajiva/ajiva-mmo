using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// First step of drawing a view's meshlets: leaves out instances outside the view, and of the rest the runs of meshlets
/// that are outside it or of a level that is too coarse or too fine. Each run left is a chunk for
/// <see cref="MeshletCullShader"/>, which handles one per workgroup.
/// </summary>
/// <remarks>
/// Like every step of <see cref="Engine.Client.Renderer.Pipelines.MeshletPipeline"/>, it is dispatched 256 workgroups wide and
/// as many rows as the work needs, because a dispatch allows no more than 65535 workgroups along one axis.
/// </remarks>
[GenerateShader]
[WgslImport(typeof(ViewUniforms))]
[WgslImport(typeof(SceneInstance))]
[WgslImport(typeof(InstancesBuffer))]
[WgslImport(typeof(MeshletRun))]
[WgslImport(typeof(MeshletRunsBuffer))]
[WgslImport(typeof(Chunk))]
[WgslImport(typeof(ChunksBuffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(ShaderCommon))]
[WgslImport(typeof(CullCommon))]
public partial class InstanceCullShader
{
    /// <summary>Up to 64 instances of one mesh in one bucket.</summary>
    public partial struct Batch(
        // Around the mesh, in object space.
        vec3 center,
        f32 radius,
        u32 firstInstance,
        u32 instanceCount,
        u32 firstRun,
        u32 runCount,
        // The top bit marks double-sided materials.
        u32 bucket,
        // 1 for a mesh that is bent, which leaves its runs' spheres wrong: all of an instance gets the same limit.
        u32 deforms,
        u32 padding0,
        u32 padding1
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

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private MeshletRunsBuffer runs;

    [Group(0), BindingMode(BindingType.Storage)]
    private ChunksBuffer chunks;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer counts;

    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer chunkDispatch;

    private void AddChunk(Chunk chunk)
    {
        const u32 rowLength = 256u;
        var place = atomicAdd(ref counts.Items[0], 1u);
        if (place < ubView.ChunkCapacity)
        {
            chunks.Items[place] = chunk;
            atomicMax(ref chunkDispatch.Items[1], place / rowLength + 1u);
        }
    }

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("workgroup_id")] uvec3 group, [Builtin("local_invocation_index")] u32 local)
    {
        const u32 rowLength = 256u;
        var index = group.y * rowLength + group.x;
        if (index < ubView.BatchCount)
        {
            var batch = batches.Items[index];
            if (local < batch.InstanceCount)
            {
                var instance = batch.FirstInstance + local;
                var i = instances.Items[instance];
                var transform = new mat4(i.Transform0, i.Transform1, i.Transform2, i.Transform3);
                var sphere = ShaderCommon.WorldSphere(transform, batch.Center, batch.Radius);
                if (CullCommon.InView(ubView, sphere))
                {
                    var scale = ShaderCommon.WorldSphere(transform, batch.Center, 1.0f).w;
                    var nearest = max(length(ubView.Eye.xyz - sphere.xyz) - sphere.w, 0.0f);
                    var allowed = select(1.0f, nearest, ubView.Eye.w != 0.0f) / (ubView.LodScale * scale);
                    for (var r = batch.FirstRun; r < batch.FirstRun + batch.RunCount; r++)
                    {
                        var run = runs.Items[r];
                        if (batch.Deforms != 0u)
                        {
                            if (run.MinError <= allowed && allowed < run.MaxParentError)
                            {
                                AddChunk(new Chunk(instance, run.FirstMeshlet, run.MeshletCount, batch.Bucket, allowed));
                            }
                        }
                        else
                        {
                            var runSphere = ShaderCommon.WorldSphere(transform, run.Center, run.Radius);
                            if (CullCommon.InView(ubView, runSphere) &&
                                CullCommon.MaybeUnseen(ubView, runSphere, run.MinError * scale) &&
                                !CullCommon.Unseen(ubView, runSphere, run.MaxParentError * scale))
                            {
                                AddChunk(new Chunk(instance, run.FirstMeshlet, run.MeshletCount, batch.Bucket, -1.0f));
                            }
                        }
                    }
                }
            }
        }
    }
}
