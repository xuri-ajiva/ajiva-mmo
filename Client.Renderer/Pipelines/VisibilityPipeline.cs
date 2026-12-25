using Client.Renderer.Culling;
using Client.Renderer.Profiling;
using Client.Renderer.Resources;
using Client.Renderer.VirtualFramebuffers;
using Client.WebGpu;
using Client.Wgsl;
using GlmSharp;
using Interception;
using WebGpuSharp;

namespace Client.Renderer.Pipelines;

/// <summary>The shaders of <see cref="VisibilityPipeline"/>; equal while none was reloaded.</summary>
internal readonly record struct VisibilityShaders(IVisibilityShader Visibility, IVisibilityResolveShader Resolve,
    ISurfaceClassifyShader Classify, ISurfaceArgumentsShader Arguments, ISurfaceSortShader Sort,
    IPbrMaterialShader Material, ISurfaceRoughnessShader Roughness, IIndirectCompositeShader Composite)
{
    public static VisibilityShaders From(IShaderManager shaders) => new(shaders.GetCurrentShader<IVisibilityShader>(),
        shaders.GetCurrentShader<IVisibilityResolveShader>(), shaders.GetCurrentShader<ISurfaceClassifyShader>(),
        shaders.GetCurrentShader<ISurfaceArgumentsShader>(), shaders.GetCurrentShader<ISurfaceSortShader>(),
        shaders.GetCurrentShader<IPbrMaterialShader>(), shaders.GetCurrentShader<ISurfaceRoughnessShader>(),
        shaders.GetCurrentShader<IIndirectCompositeShader>());
}

/// <summary>
/// Opaque rendering that draws geometry once and shades only what stays visible:
/// <list type="number">
/// <item>a multisampled pass writes which triangle covers each sample (<see cref="VisibilityShader"/>), in the two
/// phases of <see cref="MeshletPipeline"/>;</item>
/// <item><see cref="Shade"/> brings depth and ids to the G-buffer (<see cref="VisibilityResolveShader"/>), finds each
/// pixel's surfaces and sorts them by bucket (<see cref="SurfaceClassifyShader"/>), and lights a bucket at a time
/// (<see cref="PbrMaterialShader"/>);</item>
/// <item>the caller computes indirect light from the G-buffer's depth and normals
/// (<see cref="IndirectLightPipeline"/>);</item>
/// <item><see cref="ResolveRoughness"/> brings the roughness to the G-buffer, if the caller wants
/// <see cref="ReflectionPipeline"/> to follow rays from smooth surfaces;</item>
/// <item><see cref="AddIndirectLight"/> adds all that and writes the lit color (<see cref="IndirectCompositeShader"/>).</item>
/// </list>
/// </summary>
/// <remarks>Camera, lights and clusters are <see cref="ForwardPlusPipeline"/>'s, so its lights are culled first.</remarks>
[ExcludeFromInterception]
internal sealed class VisibilityPipeline : IDisposable
{
    /// <summary>Samples per texel of the visibility buffer; <c>sampleCount</c> in the shaders.</summary>
    public const u32 SampleCount = 4;

    /// <summary>
    /// How many texels of the visibility buffer a pixel is wide: 2 gives 16 samples per pixel, for hair and other things
    /// thinner than one. What is lit stays each surface once per pixel. Set it before a frame's first pass.
    /// </summary>
    public u32 TexelsAcross { get; set; } = 1;

    private const u32 TileSize = 8; // Workgroup of SurfaceClassifyShader, tileSize in PbrMaterialShader

    /// <summary>
    /// How much work the lists have room for per 8x8 tile of the screen, on average: the tile once for each bucket in it,
    /// and its pixels' further surfaces. Past that, some pixels or edges stay black.
    /// </summary>
    private const u32 WorkPerTile = 64;

    private const u32 WorkSize = 3 * sizeof(u32); // SurfaceWork

    private const u32 ArgumentsSize = 4 * sizeof(u32); // One draw's, and the dispatch's ahead of them

    // A sample's 32-bit id in two halves: no 32-bit integer format can be multisampled.
    private const TextureFormat IdFormat = TextureFormat.RG16Uint;
    private const TextureFormat DepthFormat = TextureFormat.Depth32Float;
    private const TextureFormat LightFormat = TextureFormat.RGBA16Float;

    private readonly ResourceManager _loader;
    private readonly VisibilityShaders _shaders;
    private readonly PbrPipeline _materials;
    private readonly ForwardPlusPipeline _lighting;
    private readonly GBuffer _gBuffer;

    private readonly BindGroupLayout _visibilityLayout, _resolveLayout, _classifyLayout, _argumentsLayout,
        _sortLayout, _materialLayout, _roughnessLayout, _compositeLayout;
    private readonly RenderPipeline _visibilityPipeline, _visibilityDoubleSidedPipeline, _resolvePipeline,
        _materialPipeline, _roughnessPipeline, _compositePipeline;
    private readonly ComputePipeline _classifyPipeline, _argumentsPipeline, _sortPipeline;
    private readonly Func<MeshletBucket, RenderPipeline> _visibilityPipelineFor;
    private readonly BindGroup _visibilityGroup;
    private readonly AjivaBuffer<TileUniforms> _tileUniforms;
    private readonly GpuScratchBuffer _bucketSets, _unsorted, _sorted, _totals, _arguments;

    private readonly List<BindGroup> _frameGroups = []; // Of the last frame; retired when the next one makes its own.
    private Texture? _ids, _depth, _surfaces, _directLight, _mirroredSky;
    private TextureView? _idsView, _depthView, _surfacesView, _directLightView, _mirroredSkyView;
    private (u32 Width, u32 Height) _size;

    public VisibilityPipeline(ResourceManager loader, VisibilityShaders shaders, PbrPipeline materials,
        ForwardPlusPipeline lighting, GBuffer gBuffer)
    {
        _loader = loader;
        _shaders = shaders;
        _materials = materials;
        _lighting = lighting;
        _gBuffer = gBuffer;
        var device = loader.Gpu.Device;

        _visibilityLayout = shaders.Visibility.CreateBindGroupLayout0(device);
        using (var layout = shaders.Visibility.CreatePipelineLayout(device, _visibilityLayout,
                   materials.SceneDataLayout, materials.TextureLayout))
        using (var module = shaders.Visibility.CreateShaderModule(device))
        {
            _visibilityPipeline = CreateVisibilityPipeline("Visibility", CullMode.Back);
            _visibilityDoubleSidedPipeline = CreateVisibilityPipeline("Visibility_DoubleSided", CullMode.None);

            RenderPipeline CreateVisibilityPipeline(string label, CullMode cullMode) => CreateRenderPipeline(label, layout,
                module, shaders.Visibility.VertexEntryPoint, shaders.Visibility.FragmentEntryPoint, cullMode,
                [new ColorTargetState { Format = IdFormat, WriteMask = ColorWriteMask.All }],
                Depth(DepthFormat, CompareFunction.GreaterEqual), SampleCount);
        }

        _visibilityPipelineFor = bucket => bucket.DoubleSided ? _visibilityDoubleSidedPipeline : _visibilityPipeline;

        _resolveLayout = shaders.Resolve.CreateBindGroupLayout0(device);
        using (var layout = shaders.Resolve.CreatePipelineLayout(device, _resolveLayout, materials.SceneDataLayout))
        using (var module = shaders.Resolve.CreateShaderModule(device))
        {
            _resolvePipeline = CreateRenderPipeline("Visibility_Resolve", layout, module, shaders.Resolve.VertexEntryPoint,
                shaders.Resolve.FragmentEntryPoint, CullMode.None,
                [new ColorTargetState { Format = gBuffer.ObjectAndInstanceIdFormat, WriteMask = ColorWriteMask.All }],
                Depth(gBuffer.DepthStencilFormat, CompareFunction.Always), 1);
        }

        (_classifyLayout, _classifyPipeline) = CreateComputePipeline("Surfaces: classify",
            shaders.Classify.CreateBindGroupLayout0(device), shaders.Classify.CreatePipelineLayout,
            shaders.Classify.CreateShaderModule(device), shaders.Classify.ComputeEntryPoint);
        (_argumentsLayout, _argumentsPipeline) = CreateComputePipeline("Surfaces: write draw arguments",
            shaders.Arguments.CreateBindGroupLayout0(device), shaders.Arguments.CreatePipelineLayout,
            shaders.Arguments.CreateShaderModule(device), shaders.Arguments.ComputeEntryPoint);
        (_sortLayout, _sortPipeline) = CreateComputePipeline("Surfaces: sort by bucket",
            shaders.Sort.CreateBindGroupLayout0(device), shaders.Sort.CreatePipelineLayout,
            shaders.Sort.CreateShaderModule(device), shaders.Sort.ComputeEntryPoint);

        _materialLayout = shaders.Material.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0,
            probesBufferMinSize: 0);
        using (var layout = shaders.Material.CreatePipelineLayout(device, _materialLayout, materials.SceneDataLayout,
                   materials.TextureLayout))
        using (var module = shaders.Material.CreateShaderModule(device))
        {
            _materialPipeline = CreateRenderPipeline("Visibility_Material", layout, module,
                shaders.Material.VertexEntryPoint, shaders.Material.FragmentEntryPoint, CullMode.None,
                [Added(LightFormat), Added(gBuffer.BaseColorAlphaFormat), Added(gBuffer.WorldNormalFormat),
                    Added(LightFormat)], null, 1);
        }

        _roughnessLayout = shaders.Roughness.CreateBindGroupLayout0(device);
        using (var layout = shaders.Roughness.CreatePipelineLayout(device, _roughnessLayout))
        using (var module = shaders.Roughness.CreateShaderModule(device))
        {
            _roughnessPipeline = CreateRenderPipeline("Visibility_Roughness", layout, module,
                shaders.Roughness.VertexEntryPoint, shaders.Roughness.FragmentEntryPoint, CullMode.None,
                [new ColorTargetState { Format = gBuffer.MetallicRoughnessAoFormat, WriteMask = ColorWriteMask.All }], null, 1);
        }

        _compositeLayout = shaders.Composite.CreateBindGroupLayout0(device, probesBufferMinSize: 0);
        using (var layout = shaders.Composite.CreatePipelineLayout(device, _compositeLayout))
        using (var module = shaders.Composite.CreateShaderModule(device))
        {
            _compositePipeline = CreateRenderPipeline("Visibility_IndirectComposite", layout, module,
                shaders.Composite.VertexEntryPoint, shaders.Composite.FragmentEntryPoint, CullMode.None,
                [new ColorTargetState { Format = gBuffer.EmissiveFormat, WriteMask = ColorWriteMask.All }], null, 1);
        }

        _tileUniforms = loader.CreateBuffer<TileUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Visibility Tile Uniforms");
        _bucketSets = new GpuScratchBuffer(loader, "Tile Bucket Sets", BufferUsage.Storage | BufferUsage.CopyDst);
        _unsorted = new GpuScratchBuffer(loader, "Surface Work", BufferUsage.Storage);
        _sorted = new GpuScratchBuffer(loader, "Surface Work By Bucket", BufferUsage.Storage);
        _totals = new GpuScratchBuffer(loader, "Surface Work Totals", BufferUsage.Storage | BufferUsage.CopyDst);
        _arguments = new GpuScratchBuffer(loader, "Surface Work Arguments", BufferUsage.Storage | BufferUsage.Indirect);
        _visibilityGroup = shaders.Visibility.CreateBindGroup0(device, _visibilityLayout, lighting.SceneUniforms.Buffer,
            ubSceneOffset: lighting.SceneUniforms.OffsetBytes, ubSceneSize: lighting.SceneUniforms.Size);

        static ColorTargetState Added(TextureFormat format)
        {
            var add = new BlendComponent
                { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One };
            return new ColorTargetState
                { Format = format, WriteMask = ColorWriteMask.All, Blend = new BlendState { Color = add, Alpha = add } };
        }

        static DepthStencilState Depth(TextureFormat format, CompareFunction compare) => new()
        {
            Format = format,
            DepthCompare = compare,
            DepthWriteEnabled = OptionalBool.True,
            StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
            StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
        };

        RenderPipeline CreateRenderPipeline(string label, PipelineLayout layout, ShaderModule module, string vertex,
            string fragment, CullMode cullMode, ColorTargetState[] targets, DepthStencilState? depth, u32 samples) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = layout,
                Vertex = new VertexState { Module = module, EntryPoint = vertex },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.CCW, CullMode = cullMode,
                },
                DepthStencil = depth,
                Multisample = new MultisampleState { Count = samples, Mask = u32.MaxValue },
                Fragment = new FragmentState { Module = module, EntryPoint = fragment, Targets = targets },
            });

        (BindGroupLayout, ComputePipeline) CreateComputePipeline(string label, BindGroupLayout layout,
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
    /// The multisampled depth of the visibility pass, for <see cref="MeshletPipeline.CullHidden"/>; valid once
    /// <see cref="TryBeginVisibilityPass"/> returned true.
    /// </summary>
    public TextureView Depth => _depthView!;

    /// <summary>Begins a visibility pass, or returns false while the G-buffer has no size.</summary>
    /// <param name="load">Whether to draw over what is there instead of clearing.</param>
    public bool TryBeginVisibilityPass(CommandEncoder commands, bool load, PassTimestampWrites? timestamps,
        out RenderPassEncoder pass)
    {
        if (!_gBuffer.TryGetForwardPassViews(out var color, out _, out _, out _))
        {
            pass = default;
            return false;
        }

        EnsureTargets(color.Tex.GetWidth(), color.Tex.GetHeight());
        var loadOp = load ? LoadOp.Load : LoadOp.Clear;
        pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Visibility",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = _idsView!, LoadOp = loadOp, StoreOp = StoreOp.Store },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = _depthView!,
                DepthLoadOp = loadOp,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 0.0f,
                StencilReadOnly = true,
            },
        });
        pass.SetBindGroup(0, _visibilityGroup);
        return true;
    }

    /// <summary>Draws what <paramref name="view"/> sees in the current visibility pass.</summary>
    public void Draw(RenderPassEncoder pass, MeshletView view, MeshletPhases phases) =>
        _materials.DrawView(pass, view, phases, _visibilityPipelineFor);

    /// <summary>
    /// Records the work that turns the visibility buffer into depth, ids, normals, and light arriving directly. Call at
    /// most once per submission, after all draws of <paramref name="view"/> and before another view is culled.
    /// </summary>
    /// <param name="shadows">Prepared for this frame, with its cascades rendered.</param>
    public void Shade(CommandEncoder commands, Queue queue, MeshletView view, SunShadowPipeline shadows, SkyPipeline sky,
        LightShadowPipeline lightShadows, ProbePipeline probes, FogPipeline fog, GpuTimer? timer)
    {
        foreach (var group in _frameGroups) _loader.Retire(group);
        _frameGroups.Clear();
        if (!_gBuffer.TryGetPbrGBufferPassViews(out var albedo, out var normal, out _, out _, out var objectId,
                out var depth))
            throw new InvalidOperationException("The G-buffer lost its size since the visibility pass.");

        ResolveDepthAndIds(commands, view, objectId.View, depth.View, timer?.Pass(RenderPassNames.VisibilityResolve));

        var device = _loader.Gpu.Device;
        var buckets = view.Draws.Buckets;
        if (view.Drawable) SortSurfaces(commands, queue, view, timer?.Pass(RenderPassNames.SurfaceSorting));

        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Visibility_Material",
            TimestampWrites = timer?.Pass(RenderPassNames.MaterialShading),
            ColorAttachments = [Cleared(_directLightView!), Cleared(albedo.View), Cleared(normal.View), Cleared(_mirroredSkyView!)],
        });
        if (!view.Drawable) return;

        var arguments = _arguments.Ensure(0);
        var (lights, lightsSize) = _lighting.Lights;
        pass.SetPipeline(_materialPipeline);
        pass.SetBindGroup(0, Keep(_shaders.Material.CreateBindGroup0(device, _materialLayout,
            _lighting.SceneUniforms.Buffer, lights, _lighting.ClusterLights, shadows.ReceiverUniforms.Buffer,
            fog.Uniforms.Buffer, sky.Diffuse, shadows.MapView, shadows.ShadowSampler, shadows.GlassMapView, shadows.GlassSampler,
            sky.ReflectionView, sky.Sampler, lightShadows.MapView(0), lightShadows.MapView(1), lightShadows.MapView(2),
            lightShadows.Sampler, _surfacesView!, _sorted.Ensure(0), probes.ProbesBuffer, probes.ReflectionArrayView,
            ubSceneOffset: _lighting.SceneUniforms.OffsetBytes, ubSceneSize: _lighting.SceneUniforms.Size,
            lightsBufferSize: lightsSize, ubShadowOffset: shadows.ReceiverUniforms.OffsetBytes,
            ubShadowSize: shadows.ReceiverUniforms.Size, ubFogOffset: fog.Uniforms.OffsetBytes, ubFogSize: fog.Uniforms.Size,
            probesBufferSize: probes.ProbesBufferSize)));
        _materials.BindScene(pass, view);
        MaterialTextureSet? bound = null;
        for (var i = 0; i < buckets.Length; i++)
        {
            if (buckets[i].Textures is { } textures && !ReferenceEquals(textures, bound))
                pass.SetBindGroup(2, (bound = textures).BindGroup);
            pass.DrawIndirect(arguments, (u64)(i + 1) * ArgumentsSize);
        }

        static RenderPassColorAttachment Cleared(TextureView target) => new()
            { View = target, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0) };
    }

    /// <summary>Records writing the roughness of <see cref="Shade"/>'s surfaces to <see cref="GBuffer.TryGetSurfaceView"/>.</summary>
    public void ResolveRoughness(CommandEncoder commands, PassTimestampWrites? timestamps)
    {
        if (!_gBuffer.TryGetSurfaceView(out var surface)) return;
        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Visibility_Roughness",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = surface.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
            ],
        });
        pass.SetPipeline(_roughnessPipeline);
        pass.SetBindGroup(0, Keep(_shaders.Roughness.CreateBindGroup0(_loader.Gpu.Device, _roughnessLayout,
            _directLightView!, _mirroredSkyView!)));
        pass.Draw(3, 1, 0, 0);
    }

    /// <summary>Records adding the sky's and indirect light to the result of <see cref="Shade"/>, into the lit color.</summary>
    /// <param name="indirectLight">This frame's <see cref="IndirectLightPipeline"/> result.</param>
    /// <param name="reflections">This frame's <see cref="ReflectionPipeline"/> result.</param>
    public void AddIndirectLight(CommandEncoder commands, TextureView indirectLight, TextureView reflections, SkyPipeline sky,
        ProbePipeline probes, PassTimestampWrites? timestamps)
    {
        if (!_gBuffer.TryGetPbrGBufferPassViews(out var albedo, out var normal, out _, out var color, out _, out var depth)) return;
        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Visibility_IndirectComposite",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = color.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
            ],
        });
        pass.SetPipeline(_compositePipeline);
        pass.SetBindGroup(0, Keep(_shaders.Composite.CreateBindGroup0(_loader.Gpu.Device, _compositeLayout,
            _lighting.SceneUniforms.Buffer, sky.Diffuse, _directLightView!, albedo.View, normal.View, _mirroredSkyView!,
            indirectLight, reflections, depth.DepthOnlyView, probes.ProbesBuffer,
            ubSceneOffset: _lighting.SceneUniforms.OffsetBytes, ubSceneSize: _lighting.SceneUniforms.Size,
            probesBufferSize: probes.ProbesBufferSize)));
        pass.Draw(3, 1, 0, 0);
    }

    private void ResolveDepthAndIds(CommandEncoder commands, MeshletView view, TextureView objectIds,
        TextureView depth, PassTimestampWrites? timestamps)
    {
        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Visibility_Resolve",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = objectIds, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depth,
                DepthLoadOp = LoadOp.Clear,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 0.0f,
                StencilReadOnly = true,
            },
        });
        if (!view.Drawable) return;
        pass.SetPipeline(_resolvePipeline);
        pass.SetBindGroup(0, Keep(_shaders.Resolve.CreateBindGroup0(_loader.Gpu.Device, _resolveLayout, _idsView!,
            _depthView!, _tileUniforms.Buffer, ubOffset: _tileUniforms.OffsetBytes, ubSize: _tileUniforms.Size)));
        _materials.BindScene(pass, view);
        pass.Draw(3, 1, 0, 0);
    }

    /// <summary>Records listing the tiles and pixels of every bucket, and writing a draw of them.</summary>
    private void SortSurfaces(CommandEncoder commands, Queue queue, MeshletView view, PassTimestampWrites? timestamps)
    {
        var bucketCount = (u32)view.Draws.Buckets.Length;
        var tileCounts = new uvec2((_size.Width + TileSize - 1) / TileSize, (_size.Height + TileSize - 1) / TileSize);
        var tileCount = tileCounts.x * tileCounts.y;
        var uniforms = new TileUniforms
        {
            TileCounts = tileCounts,
            BucketCount = bucketCount,
            SetLength = (bucketCount + 31) / 32,
            TexelsAcross = TexelsAcross,
        };
        queue.WriteBuffer(_tileUniforms.Buffer, _tileUniforms.OffsetBytes,
            new ReadOnlySpan<TileUniforms>(ref uniforms));

        var setsSize = (u64)tileCount * uniforms.SetLength * sizeof(u32);
        var totalsSize = (u64)(bucketCount + 1) * sizeof(u32);
        var workSize = (u64)tileCount * WorkPerTile * TexelsAcross * WorkSize;
        var sets = _bucketSets.Ensure(setsSize);
        var totals = _totals.Ensure(totalsSize);
        var unsorted = _unsorted.Ensure(workSize);
        var sorted = _sorted.Ensure(workSize);
        var arguments = _arguments.Ensure((u64)(bucketCount + 1) * ArgumentsSize);
        commands.ClearBuffer(sets, 0, setsSize);
        commands.ClearBuffer(totals, 0, totalsSize);

        var device = _loader.Gpu.Device;
        using var pass = commands.BeginComputePass(new ComputePassDescriptor
            { Label = "Visibility_Surfaces", TimestampWrites = timestamps });
        pass.SetPipeline(_classifyPipeline);
        pass.SetBindGroup(0, Keep(_shaders.Classify.CreateBindGroup0(device, _classifyLayout,
            _lighting.SceneUniforms.Buffer, _tileUniforms.Buffer, _idsView!, _depthView!, _loader.SceneBuffers.Instances.Buffer,
            view.Visible, _loader.SceneBuffers.MeshletData.Buffer, _loader.SceneBuffers.Vertices.Buffer, sets, unsorted,
            totals, _surfacesView!, ubSceneOffset: _lighting.SceneUniforms.OffsetBytes,
            ubSceneSize: _lighting.SceneUniforms.Size, ubOffset: _tileUniforms.OffsetBytes, ubSize: _tileUniforms.Size)));
        pass.DispatchWorkgroups(tileCounts.x, tileCounts.y, 1);
        pass.SetPipeline(_argumentsPipeline);
        pass.SetBindGroup(0, Keep(_shaders.Arguments.CreateBindGroup0(device, _argumentsLayout, _tileUniforms.Buffer,
            totals, arguments, ubOffset: _tileUniforms.OffsetBytes, ubSize: _tileUniforms.Size)));
        pass.DispatchWorkgroups(1, 1, 1);
        pass.SetPipeline(_sortPipeline);
        pass.SetBindGroup(0, Keep(_shaders.Sort.CreateBindGroup0(device, _sortLayout, unsorted, view.Visible, totals, sorted)));
        pass.DispatchWorkgroupsIndirect(arguments, 0);
    }

    private BindGroup Keep(BindGroup group)
    {
        _frameGroups.Add(group);
        return group;
    }

    private void EnsureTargets(u32 width, u32 height)
    {
        if (_ids is not null && _size == (width, height) && _ids.GetWidth() == width * TexelsAcross) return;

        ReleaseTargets();
        _ids = Create("Visibility Ids", IdFormat, SampleCount, across: TexelsAcross);
        _depth = Create("Visibility Depth", DepthFormat, SampleCount, across: TexelsAcross);
        _directLight = Create("Visibility Direct Light", LightFormat, 1);
        _mirroredSky = Create("Visibility Mirrored Sky", LightFormat, 1);
        _surfaces = Create("Visibility Surfaces", TextureFormat.RG32Uint, 1, TextureUsage.StorageBinding);
        (_idsView, _depthView) = (_ids.CreateView(), _depth.CreateView());
        (_surfacesView, _directLightView) = (_surfaces.CreateView(), _directLight.CreateView());
        _mirroredSkyView = _mirroredSky.CreateView();
        _size = (width, height);

        Texture Create(string label, TextureFormat format, u32 samples,
            TextureUsage written = TextureUsage.RenderAttachment, u32 across = 1) => _loader.Gpu.Device.CreateTexture(new TextureDescriptor
        {
            Label = label,
            Usage = written | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(width * across, height * across, 1),
            Format = format,
            MipLevelCount = 1,
            SampleCount = samples,
        });
    }

    private void ReleaseTargets()
    {
        if (_ids is null) return;
        _loader.Retire(_idsView!);
        _loader.Retire(_depthView!);
        _loader.Retire(_surfacesView!);
        _loader.Retire(_directLightView!);
        _loader.Retire(_mirroredSkyView!);
        _loader.Retire(_ids);
        _loader.Retire(_depth!);
        _loader.Retire(_surfaces!);
        _loader.Retire(_directLight!);
        _loader.Retire(_mirroredSky!);
        _ids = null;
    }

    public bool IsUpToDate(VisibilityShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        ReleaseTargets();
        foreach (var group in _frameGroups) _loader.Retire(group);
        _loader.Retire(_visibilityGroup);
        foreach (var pipeline in (ReadOnlySpan<RenderPipeline>)[_visibilityPipeline, _visibilityDoubleSidedPipeline,
                     _resolvePipeline, _materialPipeline, _roughnessPipeline, _compositePipeline]) _loader.Retire(pipeline);
        foreach (var pipeline in (ReadOnlySpan<ComputePipeline>)[_classifyPipeline, _argumentsPipeline, _sortPipeline])
            _loader.Retire(pipeline);
        foreach (var layout in (ReadOnlySpan<BindGroupLayout>)[_visibilityLayout, _resolveLayout, _classifyLayout,
                     _argumentsLayout, _sortLayout, _materialLayout, _roughnessLayout, _compositeLayout]) _loader.Retire(layout);
        _tileUniforms.Dispose();
        foreach (var buffer in (ReadOnlySpan<GpuScratchBuffer>)[_bucketSets, _unsorted, _sorted, _totals, _arguments])
            buffer.Dispose();
    }
}
