using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>The shaders of <see cref="MeshletPipeline"/>; equal while none was reloaded.</summary>
internal readonly record struct MeshletShaders(IInstanceCullShader Instances, IMeshletCullShader Meshlets,
    IHiddenMeshletShader Hidden, IDrawArgumentsShader Arguments, IMeshletIndexShader Indices,
    IDepthPyramidCopyShader PyramidCopy, IDepthPyramidCopyMultisampledShader PyramidCopyMultisampled,
    IDepthPyramidReduceShader PyramidReduce)
{
    public static MeshletShaders From(IShaderManager shaders) => new(shaders.GetCurrentShader<IInstanceCullShader>(),
        shaders.GetCurrentShader<IMeshletCullShader>(), shaders.GetCurrentShader<IHiddenMeshletShader>(),
        shaders.GetCurrentShader<IDrawArgumentsShader>(), shaders.GetCurrentShader<IMeshletIndexShader>(),
        shaders.GetCurrentShader<IDepthPyramidCopyShader>(),
        shaders.GetCurrentShader<IDepthPyramidCopyMultisampledShader>(), shaders.GetCurrentShader<IDepthPyramidReduceShader>());
}

/// <summary>
/// Chooses on the GPU which meshlets a view draws. Compute steps turn a view's <see cref="MeshletDrawList"/> into an
/// index buffer and one indirect draw per bucket:
/// <list type="number">
/// <item>instances outside the view go, the rest become chunks of meshlets of about the right level of detail
/// (<see cref="InstanceCullShader"/>);</item>
/// <item>meshlets of another level, outside the view or showing only their back go, the rest are listed
/// (<see cref="MeshletCullShader"/>);</item>
/// <item>each bucket gets a run of the index buffer and its draw arguments (<see cref="DrawArgumentsShader"/>);</item>
/// <item>the listed meshlets' triangles are written there (<see cref="MeshletIndexShader"/>).</item>
/// </list>
/// The camera's view also leaves out what is hidden behind something nearer, in two phases. <see cref="Cull"/> sets
/// aside the meshlets hidden in the depth of the frame before. Once the rest is drawn, <see cref="CullHidden"/> tests
/// those again in the depth so far (<see cref="HiddenMeshletShader"/>) and lists what came into view. So nothing
/// visible is ever missing; a wrong guess only costs a second look.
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
    private readonly MeshletShaders _shaders;
    private readonly (BindGroupLayout Layout, ComputePipeline Pipeline) _cullInstances, _cullMeshlets, _cullHidden,
        _writeArguments, _writeIndices;
    private readonly GpuScratchBuffer _chunks, _hidden, _visible, _indices;
    private readonly DepthPyramid _pyramid;
    private bool _overflowLogged;

    /// <param name="readable">Lets the results be copied, for tests.</param>
    public MeshletPipeline(ResourceManager loader, MeshletShaders shaders, bool readable = false)
    {
        _loader = loader;
        _shaders = shaders;
        var device = loader.Gpu.Device;

        _cullInstances = Create("Meshlets: cull instances", shaders.Instances.CreateBindGroupLayout0(device),
            shaders.Instances.CreatePipelineLayout, shaders.Instances.CreateShaderModule(device), shaders.Instances.ComputeEntryPoint);
        _cullMeshlets = Create("Meshlets: cull meshlets", shaders.Meshlets.CreateBindGroupLayout0(device),
            shaders.Meshlets.CreatePipelineLayout, shaders.Meshlets.CreateShaderModule(device), shaders.Meshlets.ComputeEntryPoint);
        _cullHidden = Create("Meshlets: cull hidden", shaders.Hidden.CreateBindGroupLayout0(device),
            shaders.Hidden.CreatePipelineLayout, shaders.Hidden.CreateShaderModule(device), shaders.Hidden.ComputeEntryPoint);
        _writeArguments = Create("Meshlets: write draw arguments", shaders.Arguments.CreateBindGroupLayout0(device),
            shaders.Arguments.CreatePipelineLayout, shaders.Arguments.CreateShaderModule(device), shaders.Arguments.ComputeEntryPoint);
        _writeIndices = Create("Meshlets: write indices", shaders.Indices.CreateBindGroupLayout0(device),
            shaders.Indices.CreatePipelineLayout, shaders.Indices.CreateShaderModule(device), shaders.Indices.ComputeEntryPoint);

        var extraUsage = readable ? BufferUsage.CopySrc : BufferUsage.None;
        _chunks = new GpuScratchBuffer(loader, "Meshlet Chunks", BufferUsage.Storage);
        _hidden = new GpuScratchBuffer(loader, "Hidden Meshlets", BufferUsage.Storage);
        _visible = new GpuScratchBuffer(loader, "Visible Meshlets", BufferUsage.Storage | extraUsage);
        _indices = new GpuScratchBuffer(loader, "Meshlet Indices", BufferUsage.Storage | BufferUsage.Index | extraUsage);
        _pyramid = new DepthPyramid(loader, shaders.PyramidCopy, shaders.PyramidCopyMultisampled, shaders.PyramidReduce);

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
    /// <param name="lodScale">See <see cref="LodScale"/>.</param>
    /// <param name="screen">The size of the view's depth buffer, to leave out what the last <see cref="CullHidden"/>
    /// saw hidden; the caller must call that again once this view's early draws are made, unless it was this same frame
    /// and this view draws only over what is there. Null leaves nothing out.</param>
    public void Cull(CommandEncoder commands, Queue queue, MeshletView view, in Frustum frustum, Vector4 eye, f32 lodScale,
        (u32 Width, u32 Height)? screen, PassTimestampWrites? timestamps)
    {
        if (screen is var (width, height)) _pyramid.EnsureSize(width, height);
        var draws = view.Draws;
        (view.Drawable, view.LateDrawable) = (!draws.Batches.IsEmpty, false);
        if (!view.Drawable) return;

        var most = draws.Most;
        var chunks = _chunks.Ensure(most.Chunks * (u64)Unsafe.SizeOf<Chunk>());
        var hidden = _hidden.Ensure(screen is not null ? most.Meshlets * (u64)Unsafe.SizeOf<HiddenMeshlet>() : 16);
        view.Visible = _visible.Ensure(most.Meshlets * (u64)Unsafe.SizeOf<VisibleMeshlet>());
        view.Indices = _indices.Ensure(most.Triangles * 3 * sizeof(u32));
        var uniforms = new ViewUniforms
        {
            EyeRef = eye,
            BatchCount = (u32)draws.Batches.Length,
            BucketCount = (u32)draws.Buckets.Length,
            ChunkCapacity = Capacity(chunks, (u64)Unsafe.SizeOf<Chunk>()),
            // A drawn index has 24 bits for the meshlet.
            MeshletCapacity = Math.Min(Capacity(view.Visible, (u64)Unsafe.SizeOf<VisibleMeshlet>()), 1 << 24),
            TriangleCapacity = Capacity(view.Indices, 3 * sizeof(u32)),
            LodScale = lodScale,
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

        view.Write(queue, uniforms, screen is not null ? _pyramid.Occluders : default);
        var groups = BindGroups(view, chunks, hidden);
        using var pass = commands.BeginComputePass(new ComputePassDescriptor
            { Label = $"{view.Label}: cull", TimestampWrites = timestamps });
        pass.SetPipeline(_cullInstances.Pipeline);
        pass.SetBindGroup(0, groups.Instances);
        pass.DispatchWorkgroups(RowLength, (uniforms.BatchCount + RowLength - 1) / RowLength, 1);
        pass.SetPipeline(_cullMeshlets.Pipeline);
        pass.SetBindGroup(0, groups.Meshlets);
        pass.DispatchWorkgroupsIndirect(view.ChunkDispatch, 0);
        WriteDraws(pass, groups.Arguments, groups.Indices, view.Arguments);

        static u32 Capacity(Buffer buffer, u64 stride) => (u32)Math.Min(buffer.GetSize() / stride, u32.MaxValue);
    }

    /// <summary>
    /// Records the second look at what <see cref="Cull"/> set aside, in the depth of what it kept. Then the view's
    /// late draws follow. The depth is kept for the next frame's <see cref="Cull"/>.
    /// </summary>
    /// <param name="multisampled">Whether <paramref name="depth"/> has <see cref="VisibilityPipeline.SampleCount"/>
    /// samples instead of one.</param>
    /// <param name="depth">Drawn with <paramref name="viewMatrix"/> and the perspective
    /// <paramref name="projection"/>.</param>
    public void CullHidden(CommandEncoder commands, Queue queue, MeshletView view, TextureView depth,
        bool multisampled, Matrix4x4 viewMatrix, Matrix4x4 projection, GpuTimer? timer)
    {
        if (!view.Drawable) return;
        _pyramid.Build(commands, depth, multisampled, viewMatrix, projection, timer?.Pass(RenderPassNames.DepthPyramid));
        view.LateDrawable = true;
        view.WriteLateOccluders(queue, _pyramid.Occluders);
        var groups = view.Groups!;
        using var pass = commands.BeginComputePass(new ComputePassDescriptor
            { Label = $"{view.Label}: cull hidden", TimestampWrites = timer?.Pass(RenderPassNames.GeometryCulling) });
        pass.SetPipeline(_cullHidden.Pipeline);
        pass.SetBindGroup(0, groups.Hidden);
        pass.DispatchWorkgroupsIndirect(view.HiddenDispatch, 0);
        WriteDraws(pass, groups.LateArguments, groups.LateIndices, view.LateArguments);
    }

    private void WriteDraws(ComputePassEncoder pass, BindGroup writeArguments, BindGroup writeIndices, Buffer arguments)
    {
        pass.SetPipeline(_writeArguments.Pipeline);
        pass.SetBindGroup(0, writeArguments);
        pass.DispatchWorkgroups(1, 1, 1);
        pass.SetPipeline(_writeIndices.Pipeline);
        pass.SetBindGroup(0, writeIndices);
        pass.DispatchWorkgroupsIndirect(arguments, 0);
    }

    private MeshletView.CullGroups BindGroups(MeshletView view, Buffer chunks, Buffer hidden)
    {
        var scene = _loader.SceneBuffers;
        var b = new MeshletView.CullBuffers(this, _pyramid.View, view.Batches, view.Counts, view.Arguments,
            view.LateArguments, scene.Instances.Buffer, scene.MeshletRuns.Buffer, scene.Meshlets.Buffer, scene.MeshletData.Buffer, chunks, hidden,
            view.Visible, view.Indices);
        if (view.Groups is { } groups && groups.Buffers == b) return groups;

        view.ReleaseGroups();
        var device = _loader.Gpu.Device;
        var uniforms = view.Uniforms.Buffer;
        return view.Groups = new MeshletView.CullGroups
        {
            Buffers = b,
            Instances = _shaders.Instances.CreateBindGroup0(device, _cullInstances.Layout, uniforms, b.Batches, b.Instances,
                b.Runs, b.Chunks, b.Counts, view.ChunkDispatch),
            Meshlets = _shaders.Meshlets.CreateBindGroup0(device, _cullMeshlets.Layout, uniforms, b.Chunks, b.Instances,
                b.Meshlets, b.Visible, b.Counts, b.Hidden, view.HiddenDispatch, view.Occluders.Buffer, b.Pyramid),
            Arguments = WriteArguments(b.Arguments),
            Indices = WriteIndices(b.Arguments),
            Hidden = _shaders.Hidden.CreateBindGroup0(device, _cullHidden.Layout, uniforms, b.Hidden, view.HiddenDispatch,
                b.Instances, b.Meshlets, b.Visible, b.Counts, view.LateOccluders.Buffer, b.Pyramid),
            LateArguments = WriteArguments(b.LateArguments),
            LateIndices = WriteIndices(b.LateArguments),
        };

        BindGroup WriteArguments(Buffer arguments) => _shaders.Arguments.CreateBindGroup0(device, _writeArguments.Layout,
            uniforms, b.Counts, arguments);
        BindGroup WriteIndices(Buffer arguments) => _shaders.Indices.CreateBindGroup0(device, _writeIndices.Layout,
            b.Visible, b.MeshletData, arguments, b.Indices);
    }

    public bool IsUpToDate(MeshletShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        foreach (var (layout, pipeline) in new[] { _cullInstances, _cullMeshlets, _cullHidden, _writeArguments, _writeIndices })
        {
            _loader.Retire(pipeline);
            _loader.Retire(layout);
        }

        _chunks.Dispose();
        _hidden.Dispose();
        _visible.Dispose();
        _indices.Dispose();
        _pyramid.Dispose();
    }
}
