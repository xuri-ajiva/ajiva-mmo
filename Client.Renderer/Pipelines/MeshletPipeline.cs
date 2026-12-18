using System.Numerics;
using System.Runtime.CompilerServices;
using Client.Renderer.Culling;
using Client.Renderer.Resources;
using Client.WebGpu;
using Client.Wgsl;
using GlmSharp;
using Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Client.Renderer.Pipelines;

/// <summary>
/// Chooses on the GPU which meshlets a view draws. Four compute steps turn a view's <see cref="MeshletDrawList"/> into
/// an index buffer and one indirect draw per bucket:
/// <list type="number">
/// <item>instances outside the view go, the rest become chunks of meshlets (<see cref="InstanceCullShader"/>);</item>
/// <item>meshlets outside the view or showing only their back go, the rest are listed
/// (<see cref="MeshletCullShader"/>);</item>
/// <item>each bucket gets a run of the index buffer and its draw arguments (<see cref="DrawArgumentsShader"/>);</item>
/// <item>the listed meshlets' triangles are written there (<see cref="MeshletIndexShader"/>).</item>
/// </list>
/// </summary>
/// <remarks>
/// The large buffers are shared by all views, so a view is drawn before the next one is culled. They are sized for
/// nothing being culled; a scene past what the device allows for a buffer loses meshlets, which is logged once.
/// </remarks>
[ExcludeFromInterception]
internal sealed class MeshletPipeline : IDisposable
{
    internal const u32 RowLength = 256; // rowLength in the shaders

    private readonly ResourceManager _loader;
    private readonly IInstanceCullShader _instanceShader;
    private readonly IMeshletCullShader _meshletShader;
    private readonly IDrawArgumentsShader _argumentsShader;
    private readonly IMeshletIndexShader _indexShader;
    private readonly (BindGroupLayout Layout, ComputePipeline Pipeline) _cullInstances, _cullMeshlets, _writeArguments,
        _writeIndices;
    private readonly GpuScratchBuffer _chunks, _visible, _indices;
    private bool _overflowLogged;

    /// <param name="readable">Lets the results be copied, for tests.</param>
    public MeshletPipeline(ResourceManager loader, IInstanceCullShader instanceShader, IMeshletCullShader meshletShader,
        IDrawArgumentsShader argumentsShader, IMeshletIndexShader indexShader, bool readable = false)
    {
        _loader = loader;
        _instanceShader = instanceShader;
        _meshletShader = meshletShader;
        _argumentsShader = argumentsShader;
        _indexShader = indexShader;
        var device = loader.Gpu.Device;

        _cullInstances = Create("Meshlets: cull instances", instanceShader.CreateBindGroupLayout0(device),
            instanceShader.CreatePipelineLayout, instanceShader.CreateShaderModule(device), instanceShader.ComputeEntryPoint);
        _cullMeshlets = Create("Meshlets: cull meshlets", meshletShader.CreateBindGroupLayout0(device),
            meshletShader.CreatePipelineLayout, meshletShader.CreateShaderModule(device), meshletShader.ComputeEntryPoint);
        _writeArguments = Create("Meshlets: write draw arguments", argumentsShader.CreateBindGroupLayout0(device),
            argumentsShader.CreatePipelineLayout, argumentsShader.CreateShaderModule(device), argumentsShader.ComputeEntryPoint);
        _writeIndices = Create("Meshlets: write indices", indexShader.CreateBindGroupLayout0(device),
            indexShader.CreatePipelineLayout, indexShader.CreateShaderModule(device), indexShader.ComputeEntryPoint);

        var extraUsage = readable ? BufferUsage.CopySrc : BufferUsage.None;
        _chunks = new GpuScratchBuffer(loader, "Meshlet Chunks", BufferUsage.Storage);
        _visible = new GpuScratchBuffer(loader, "Visible Meshlets", BufferUsage.Storage | extraUsage);
        _indices = new GpuScratchBuffer(loader, "Meshlet Indices", BufferUsage.Storage | BufferUsage.Index | extraUsage);

        (BindGroupLayout, ComputePipeline) Create(string label, BindGroupLayout layout,
            Func<Device, BindGroupLayout, string, PipelineLayout> createLayout, ShaderModule module, string entryPoint)
        {
            using var pipelineLayout = createLayout(device, layout, label);
            using (module)
            {
                return (layout, device.CreateComputePipelineSync(new ComputePipelineDescriptor
                {
                    Label = label,
                    Layout = pipelineLayout,
                    Compute = new ComputeState { Module = module, EntryPoint = entryPoint },
                }));
            }
        }
    }



    /// <summary>
    /// Records the culling of <paramref name="view"/>'s draw list; afterwards passes in later commands draw it. Cull a
    /// view at most once per submission: its inputs are written through the queue.
    /// </summary>
    /// <param name="frustum">What the view sees.</param>
    /// <param name="eye">The eye's position with w 1, or the direction of an orthographic view with w 0.</param>
    public void Cull(CommandEncoder commands, Queue queue, MeshletView view, in Frustum frustum, Vector4 eye,
        PassTimestampWrites? timestamps)
    {
        var draws = view.Draws;
        view.Drawable = !draws.Batches.IsEmpty;
        if (!view.Drawable) return;

        var most = draws.Most;
        var chunks = _chunks.Ensure(most.Chunks * (u64)Unsafe.SizeOf<InstanceCullShader.Chunk>());
        view.Visible = _visible.Ensure(most.Meshlets * (u64)Unsafe.SizeOf<MeshletCullShader.VisibleMeshlet>());
        view.Indices = _indices.Ensure(most.Triangles * 3 * sizeof(u32));
        var uniforms = new InstanceCullShader.ViewUniforms
        {
            EyeRef = eye,
            BatchCount = (u32)draws.Batches.Length,
            BucketCount = (u32)draws.Buckets.Length,
            ChunkCapacity = Capacity(chunks, (u64)Unsafe.SizeOf<InstanceCullShader.Chunk>()),
            // A drawn index has 24 bits for the meshlet.
            MeshletCapacity = Math.Min(Capacity(view.Visible, (u64)Unsafe.SizeOf<MeshletCullShader.VisibleMeshlet>()), 1 << 24),
            TriangleCapacity = Capacity(view.Indices, 3 * sizeof(u32)),
        };
        Span<Vector4> planes = stackalloc Vector4[Frustum.PlaneCount];
        frustum.CopyPlanes(planes);
        (uniforms.Plane0Ref, uniforms.Plane1Ref, uniforms.Plane2Ref) = (planes[0], planes[1], planes[2]);
        (uniforms.Plane3Ref, uniforms.Plane4Ref, uniforms.Plane5Ref) = (planes[3], planes[4], planes[5]);
        if (!_overflowLogged && (most.Chunks > uniforms.ChunkCapacity || most.Meshlets > uniforms.MeshletCapacity ||
                                 most.Triangles > uniforms.TriangleCapacity))
        {
            _overflowLogged = true;
            _loader.Logger.LogWarning("The scene has {Meshlets} meshlets with {Triangles} triangles, more than one view " +
                "can draw on this GPU ({MeshletCapacity}, {TriangleCapacity}); meshlets go missing when too many are in view.",
                most.Meshlets, most.Triangles, uniforms.MeshletCapacity, uniforms.TriangleCapacity);
        }

        view.Write(queue, uniforms);
        var groups = BindGroups(view, chunks);
        using var pass = commands.BeginComputePass(new ComputePassDescriptor
            { Label = view.Label, TimestampWrites = timestamps });
        pass.SetPipeline(_cullInstances.Pipeline);
        pass.SetBindGroup(0, groups.Instances);
        pass.DispatchWorkgroups(RowLength, (uniforms.BatchCount + RowLength - 1) / RowLength, 1);
        pass.SetPipeline(_cullMeshlets.Pipeline);
        pass.SetBindGroup(0, groups.Meshlets);
        pass.DispatchWorkgroupsIndirect(view.ChunkDispatch, 0);
        pass.SetPipeline(_writeArguments.Pipeline);
        pass.SetBindGroup(0, groups.Arguments);
        pass.DispatchWorkgroups(1, 1, 1);
        pass.SetPipeline(_writeIndices.Pipeline);
        pass.SetBindGroup(0, groups.Indices);
        pass.DispatchWorkgroupsIndirect(view.Arguments, 0);

        static u32 Capacity(Buffer buffer, u64 stride) => (u32)Math.Min(buffer.GetSize() / stride, u32.MaxValue);
    }

    private MeshletView.CullGroups BindGroups(MeshletView view, Buffer chunks)
    {
        var scene = _loader.SceneBuffers;
        var buffers = new MeshletView.CullBuffers(this, view.Uniforms.Buffer, view.Batches, view.Counts, view.ChunkDispatch,
            view.Arguments, scene.Instances.Buffer, scene.Meshlets.Buffer, scene.Triangles.Buffer, chunks, view.Visible,
            view.Indices);
        if (view.Groups is { } groups && groups.Buffers == buffers) return groups;

        view.ReleaseGroups(_loader);
        var device = _loader.Gpu.Device;
        groups = new MeshletView.CullGroups(buffers,
            _instanceShader.CreateBindGroup0(device, _cullInstances.Layout, buffers.Uniforms, buffers.Batches,
                buffers.Instances, buffers.Chunks, buffers.Counts, buffers.ChunkDispatch),
            _meshletShader.CreateBindGroup0(device, _cullMeshlets.Layout, buffers.Uniforms, buffers.Chunks,
                buffers.Instances, buffers.Meshlets, buffers.Visible, buffers.Counts),
            _argumentsShader.CreateBindGroup0(device, _writeArguments.Layout, buffers.Uniforms, buffers.Counts,
                buffers.Arguments),
            _indexShader.CreateBindGroup0(device, _writeIndices.Layout, buffers.Visible, buffers.Triangles,
                buffers.Arguments, buffers.Indices));
        view.Groups = groups;
        return groups;
    }

    public bool IsUpToDate(IInstanceCullShader instanceShader, IMeshletCullShader meshletShader,
        IDrawArgumentsShader argumentsShader, IMeshletIndexShader indexShader) =>
        _instanceShader == instanceShader && _meshletShader == meshletShader && _argumentsShader == argumentsShader &&
        _indexShader == indexShader;

    public void Dispose()
    {
        foreach (var (layout, pipeline) in new[] { _cullInstances, _cullMeshlets, _writeArguments, _writeIndices })
        {
            _loader.Retire(pipeline);
            _loader.Retire(layout);
        }

        _chunks.Dispose();
        _visible.Dispose();
        _indices.Dispose();
    }
}
