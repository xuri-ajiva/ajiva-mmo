using System.Numerics;
using System.Runtime.InteropServices;
using Client.Renderer.Culling;
using Client.Renderer.Resources;
using Client.Renderer.VirtualFramebuffers;
using Client.WebGpu;
using Client.Wgsl;
using GlmSharp;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Client.Renderer.Pipelines;

/// <summary>
/// Forward+ opaque rendering in three steps:
/// <list type="number">
/// <item>a prepass, one sample per pixel, writes the G-buffer's depth, normals, roughness and ids
/// (<see cref="PbrDepthPrepassShader"/>);
/// transparency, gizmos and picking test against those, as they do after the deferred G-buffer pass;</item>
/// <item>a compute pass sorts the lights into view clusters (<see cref="ClusterLightCullingShader"/>);</item>
/// <item>the caller renders the sun's shadow cascades (<see cref="SunShadowPipeline"/>);</item>
/// <item>between these and the lit pass, the caller computes ambient occlusion and indirect light from the prepass
/// (<see cref="IndirectLightPipeline"/>) and what surfaces mirror (<see cref="ReflectionPipeline"/>);</item>
/// <item>a multisampled pass with its own depth draws each mesh lit by its cluster's lights
/// (<see cref="PbrForwardShader"/>) and resolves into the G-buffer's lit-color target.</item>
/// </list>
/// </summary>
/// <remarks>
/// Material texture groups come from <see cref="PbrPipeline.UpdateTextures"/>; both render pipelines are built with the
/// same group layouts, so they bind here unchanged.
/// </remarks>
public sealed class ForwardPlusPipeline : IDisposable
{
    /// <summary>Screen tiles across, tiles down, and depth slices.</summary>
    public static readonly uvec3 ClusterCounts = new(16, 9, 24);

    /// <summary>Samples per pixel of the lit pass; <c>sampleCount</c> in <see cref="PbrForwardShader"/>.</summary>
    public const u32 SampleCount = 4;

    /// <summary>u32 entries per cluster in <see cref="ClusterLights"/>, see <see cref="ClusterLightCullingShader"/>.</summary>
    public static u32 ClusterStride(u32 lightCount)
    {
        var words = (lightCount + 31) / 32;
        return (words + 31) / 32 + words;
    }

    /// <summary>
    /// The view depths the slices span, in metres. Points nearer fall into the first slice, further ones into the
    /// last; the camera's own near and far planes (0.01 and 100 km) would waste most slices on nothing.
    /// </summary>
    private const f32 SliceNear = 0.1f, SliceFar = 400f;

    private const u32 CullWorkgroupSize = 64;
    private const TextureFormat MultisampledDepthFormat = TextureFormat.Depth32Float;

    private static u32 ClusterTotal => ClusterCounts.x * ClusterCounts.y * ClusterCounts.z;

    private readonly ResourceManager _loader;
    private readonly GBuffer _gBuffer;
    private readonly PbrPipeline _materials;
    private readonly IPbrForwardShader _forwardShader;
    private readonly IPbrDepthPrepassShader _prepassShader;
    private readonly IClusterLightCullingShader _cullShader;

    private readonly RenderPipeline _litPipeline;
    private readonly RenderPipeline _litDoubleSidedPipeline; // Same, without back-face culling
    private readonly RenderPipeline _prepassPipeline;
    private readonly RenderPipeline _prepassDoubleSidedPipeline;
    private readonly Func<MeshletBucket, RenderPipeline> _litPipelineFor, _prepassPipelineFor;
    private readonly ComputePipeline _cullPipeline;
    private readonly BindGroupLayout _litSceneLayout;
    private readonly BindGroupLayout _prepassSceneLayout;
    private readonly BindGroupLayout _cullLayout;

    private readonly AjivaBuffer<SceneUniform> _sceneUniforms;
    private readonly AjivaBuffer<ClusterLightCullingShader.CullUniforms> _cullUniforms;
    private readonly GpuScratchBuffer _clusterLights;
    private readonly BindGroup _prepassSceneBindGroup;

    private BindGroup? _litSceneBindGroup;
    private LitSceneGroupKey? _litSceneKey;
    private BindGroup? _cullBindGroup;
    private (Buffer Lights, u64 LightsSize, Buffer Clusters, u64 ClustersSize)? _cullKey;
    private Buffer? _lights;
    private u64 _lightsSize, _clusterLightsSize;

    internal readonly record struct LitSceneGroupKey(
        Buffer Lights, u64 LightsSize, Buffer Clusters, u64 ClustersSize, TextureView IndirectLight,
        TextureView Reflections, Buffer ShadowUniforms, u64 ShadowOffset, u64 ShadowSize, TextureView ShadowMap, Sampler ShadowSampler,
        TextureView GlassMap, Sampler GlassSampler, Buffer SkyDiffuse, TextureView SkyReflection, Sampler SkySampler,
        TextureView LightShadows0, TextureView LightShadows1, TextureView LightShadows2, Sampler LightShadowSampler,
        Buffer FogUniforms, u64 FogOffset, u64 FogSize, TextureView FogView,
        Buffer Probes, u64 ProbesSize, TextureView ProbeReflections);

    // The lit pass's own multisampled color and depth; the color is thrown away after it is resolved.
    private Texture? _msaaColor;
    private TextureView? _msaaColorView;
    private Texture? _msaaDepth;
    private TextureView? _msaaDepthView;
    private (u32 Width, u32 Height) _msaaSize;

    /// <param name="materials">Supplies the scene buffers and material textures (groups 1 and 2).</param>
    public ForwardPlusPipeline(ResourceManager loader, IPbrForwardShader forwardShader,
        IPbrDepthPrepassShader prepassShader, IClusterLightCullingShader cullShader, PbrPipeline materials,
        GBuffer gBuffer)
    {
        _loader = loader;
        _gBuffer = gBuffer;
        _materials = materials;
        _forwardShader = forwardShader;
        _prepassShader = prepassShader;
        _cullShader = cullShader;
        var device = loader.Gpu.Device;

        _litSceneLayout = forwardShader.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0,
            probesBufferMinSize: 0);
        _prepassSceneLayout = prepassShader.CreateBindGroupLayout0(device);
        _cullLayout = cullShader.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0);
        using var litLayout =
            forwardShader.CreatePipelineLayout(device, _litSceneLayout, materials.SceneDataLayout, materials.TextureLayout);
        using var prepassLayout = prepassShader.CreatePipelineLayout(device, _prepassSceneLayout,
            materials.SceneDataLayout, materials.TextureLayout);
        using var cullPipelineLayout = cullShader.CreatePipelineLayout(device, _cullLayout);

        using var litModule = forwardShader.CreateShaderModule(device);
        using var prepassModule = prepassShader.CreateShaderModule(device);
        using var cullModule = cullShader.CreateShaderModule(device);

        var litTarget = new ColorTargetState { Format = gBuffer.EmissiveFormat, WriteMask = ColorWriteMask.All };
        ColorTargetState[] prepassTargets =
        [
            new() { Format = gBuffer.WorldNormalFormat, WriteMask = ColorWriteMask.All },
            new() { Format = gBuffer.ObjectAndInstanceIdFormat, WriteMask = ColorWriteMask.All },
            new() { Format = gBuffer.MetallicRoughnessAoFormat, WriteMask = ColorWriteMask.All },
        ];
        var lit = (litModule, forwardShader.VertexEntryPoint, forwardShader.FragmentEntryPoint);
        var prepass = (prepassModule, prepassShader.VertexEntryPoint, prepassShader.FragmentEntryPoint);
        _litPipeline = CreateRenderPipeline("PBR_ForwardPlus", CullMode.Back, litLayout, lit, [litTarget],
            MultisampledDepthFormat, SampleCount);
        _litDoubleSidedPipeline = CreateRenderPipeline("PBR_ForwardPlus_DoubleSided", CullMode.None, litLayout, lit,
            [litTarget], MultisampledDepthFormat, SampleCount);
        _prepassPipeline = CreateRenderPipeline("PBR_ForwardPlus_Prepass", CullMode.Back, prepassLayout, prepass,
            prepassTargets, gBuffer.DepthStencilFormat, 1);
        _prepassDoubleSidedPipeline = CreateRenderPipeline("PBR_ForwardPlus_Prepass_DoubleSided", CullMode.None,
            prepassLayout, prepass, prepassTargets, gBuffer.DepthStencilFormat, 1);
        _litPipelineFor = bucket => bucket.DoubleSided ? _litDoubleSidedPipeline : _litPipeline;
        _prepassPipelineFor = bucket => bucket.DoubleSided ? _prepassDoubleSidedPipeline : _prepassPipeline;
        _cullPipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Label = "ClusterLightCulling",
            Layout = cullPipelineLayout,
            Compute = new ComputeState { Module = cullModule, EntryPoint = cullShader.ComputeEntryPoint },
        });

        _sceneUniforms = loader.CreateBuffer<SceneUniform>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Forward+ Scene Uniforms");
        _cullUniforms = loader.CreateBuffer<ClusterLightCullingShader.CullUniforms>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Forward+ Cull Uniforms");
        _clusterLights = new GpuScratchBuffer(loader, "Forward+ Cluster Lights", BufferUsage.Storage);
        _prepassSceneBindGroup = prepassShader.CreateBindGroup0(device, _prepassSceneLayout, _sceneUniforms.Buffer,
            ubSceneOffset: _sceneUniforms.OffsetBytes, ubSceneSize: _sceneUniforms.Size);

        RenderPipeline CreateRenderPipeline(string label, CullMode cullMode, PipelineLayout layout,
            (ShaderModule Module, string Vertex, string Fragment) shader, ColorTargetState[] targets,
            TextureFormat depthFormat, u32 sampleCount) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = layout,
                Vertex = new VertexState { Module = shader.Module, EntryPoint = shader.Vertex },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList,
                    FrontFace = FrontFace.CCW,
                    CullMode = cullMode,
                },
                DepthStencil = new DepthStencilState
                {
                    Format = depthFormat,
                    DepthCompare = CompareFunction.GreaterEqual,
                    DepthWriteEnabled = OptionalBool.True,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                },
                Multisample = new MultisampleState { Count = sampleCount, Mask = u32.MaxValue },
                Fragment = new FragmentState
                {
                    Module = shader.Module,
                    EntryPoint = shader.Fragment,
                    Targets = targets,
                },
            });
    }

    /// <summary>This frame's camera, written by <see cref="CullLights"/>.</summary>
    internal AjivaBuffer<SceneUniform> SceneUniforms => _sceneUniforms;

    /// <summary>The lights given to <see cref="CullLights"/>, and how many bytes of the buffer they take.</summary>
    internal (Buffer Buffer, u64 Size) Lights =>
        (_lights ?? throw new InvalidOperationException("The lights haven't been culled yet."), _lightsSize);

    /// <summary>The lit pass's depth, one per sample; null before the first.</summary>
    internal TextureView? MultisampledDepth => _msaaDepthView;

    /// <summary>The layout of <see cref="CreateLitSceneGroup"/> (group 0 of <see cref="PbrForwardShader"/>).</summary>
    internal BindGroupLayout LitSceneLayout => _litSceneLayout;

    /// <summary>The lights of every cluster, see <see cref="ClusterLightCullingShader"/>.</summary>
    internal Buffer ClusterLights => _clusterLights.Ensure(_clusterLightsSize);

    /// <summary>Writes this frame's camera and light uniforms and sorts the lights into clusters.</summary>
    /// <param name="lights">Holds <paramref name="lightCount"/> <see cref="LightData"/>.</param>
    public void CullLights(Queue queue, Matrix4x4 view, Matrix4x4 projection, Vector3 cameraPosition, f32 time,
        Vector3 ambientColor, SurfaceView surfaceView, Extent3D viewport, Buffer lights, u32 lightCount,
        PassTimestampWrites? timestamps)
    {
        var scene = new SceneUniform
        {
            ViewRef = view,
            ProjectionRef = projection,
            CameraPositionRef = cameraPosition,
            Time = time,
            AmbientColorRef = ambientColor,
            LightCount = lightCount,
            ClusterCounts = ClusterCounts,
            SliceNear = SliceNear,
            ViewportSize = new vec2(viewport.Width, viewport.Height),
            SliceFar = SliceFar,
            SurfaceView = (u32)surfaceView,
        };
        queue.WriteBuffer(_sceneUniforms.Buffer, _sceneUniforms.OffsetBytes,
            new ReadOnlySpan<SceneUniform>(ref scene));

        var cull = new ClusterLightCullingShader.CullUniforms
        {
            ViewRef = view,
            ClusterCounts = ClusterCounts,
            LightCount = lightCount,
            // System.Numerics keeps the x and y scale of a perspective projection in M11 and M22.
            ProjectionScale = new vec2(projection.M11, projection.M22),
            SliceNear = SliceNear,
            SliceFar = SliceFar,
        };
        queue.WriteBuffer(_cullUniforms.Buffer, _cullUniforms.OffsetBytes,
            new ReadOnlySpan<ClusterLightCullingShader.CullUniforms>(ref cull));

        var lightsSize = (u64)Marshal.SizeOf<LightData>() * lightCount;
        (_lights, _lightsSize) = (lights, lightsSize);
        _clusterLightsSize = (u64)ClusterTotal * ClusterStride(lightCount) * sizeof(u32);
        var clusterLights = ClusterLights;
        var cullKey = (lights, lightsSize, clusterLights, _clusterLightsSize);
        if (_cullBindGroup is null || _cullKey != cullKey)
        {
            if (_cullBindGroup is not null) _loader.Retire(_cullBindGroup);
            _cullBindGroup = _cullShader.CreateBindGroup0(_loader.Gpu.Device, _cullLayout, _cullUniforms.Buffer, lights,
                clusterLights, ubCullOffset: _cullUniforms.OffsetBytes, ubCullSize: _cullUniforms.Size,
                lightsBufferSize: lightsSize, clusterLightsSize: _clusterLightsSize);
            _cullKey = cullKey;
        }

        using var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
            { Label = "ClusterLightCulling" });
        using (var pass = commands.BeginComputePass(new ComputePassDescriptor
                   { Label = "ClusterLightCulling", TimestampWrites = timestamps }))
        {
            pass.SetPipeline(_cullPipeline);
            pass.SetBindGroup(0, _cullBindGroup);
            pass.DispatchWorkgroups((ClusterTotal + CullWorkgroupSize - 1) / CullWorkgroupSize, 1, 1);
        }

        commands.FinishAndSubmit(queue);
    }

    /// <summary>Begins a prepass, or returns false while the G-buffer has no size.</summary>
    /// <param name="load">Whether to draw over what is there instead of clearing.</param>
    internal bool TryBeginPrepass(CommandEncoder commands, bool load, PassTimestampWrites? timestamps,
        out RenderPassEncoder pass)
    {
        var loadOp = load ? LoadOp.Load : LoadOp.Clear;
        if (!_gBuffer.TryGetForwardPassViews(out _, out var normal, out var objectId, out var depth) ||
            !_gBuffer.TryGetSurfaceView(out var surface))
        {
            pass = default;
            return false;
        }

        pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "PBR_ForwardPlus_Prepass",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment
                {
                    View = normal.View, LoadOp = loadOp, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0),
                },
                new RenderPassColorAttachment
                {
                    View = objectId.View, LoadOp = loadOp, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0),
                },
                new RenderPassColorAttachment
                {
                    View = surface.View, LoadOp = loadOp, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0),
                },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depth.View,
                DepthLoadOp = loadOp,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 0.0f,
                // The depth format has no stencil aspect, so the stencil load and store ops stay undefined.
                StencilReadOnly = true,
            },
        });
        pass.SetBindGroup(0, _prepassSceneBindGroup);
        return true;
    }

    /// <summary>
    /// Begins the multisampled lit pass, which resolves into the lit-color target, or returns false while the G-buffer
    /// has no size or <see cref="CullLights"/> hasn't run.
    /// </summary>
    /// <param name="indirectLight">This frame's <see cref="IndirectLightPipeline"/> result.</param>
    /// <param name="reflections">This frame's <see cref="ReflectionPipeline"/> result.</param>
    /// <param name="shadows">Prepared for this frame, with its cascades rendered.</param>
    internal bool TryBeginLitPass(CommandEncoder commands, TextureView indirectLight, TextureView reflections, SunShadowPipeline shadows,
        SkyPipeline sky, LightShadowPipeline lightShadows, FogPipeline fog, ProbePipeline probes,
        PassTimestampWrites? timestamps, out RenderPassEncoder pass)
    {
        if (!_gBuffer.TryGetForwardPassViews(out var color, out _, out _, out _) || _lights is null)
        {
            pass = default;
            return false;
        }

        var litKey = GetLitSceneGroupKey(indirectLight, reflections, shadows, sky, lightShadows, fog, probes);
        if (_litSceneBindGroup is null || _litSceneKey != litKey)
        {
            if (_litSceneBindGroup is not null) _loader.Retire(_litSceneBindGroup);
            _litSceneBindGroup = CreateLitSceneGroup(litKey);
            _litSceneKey = litKey;
        }

        var (colorView, depthView) = EnsureMultisampledTargets(color.Tex.GetWidth(), color.Tex.GetHeight());
        pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "PBR_ForwardPlus_Lit",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment
                {
                    View = colorView, ResolveTarget = color.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Discard,
                    ClearValue = new Color(0, 0, 0, 0),
                },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depthView,
                DepthLoadOp = LoadOp.Clear,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 0.0f,
                StencilReadOnly = true,
            },
        });
        pass.SetBindGroup(0, _litSceneBindGroup);
        return true;
    }

    internal LitSceneGroupKey GetLitSceneGroupKey(TextureView indirectLight, TextureView reflections,
        SunShadowPipeline shadows, SkyPipeline sky, LightShadowPipeline lightShadows, FogPipeline fog, ProbePipeline probes)
    {
        var (lights, lightsSize) = Lights;
        return new LitSceneGroupKey(lights, lightsSize, ClusterLights, _clusterLightsSize, indirectLight, reflections,
            shadows.ReceiverUniforms.Buffer, shadows.ReceiverUniforms.OffsetBytes, shadows.ReceiverUniforms.Size,
            shadows.MapView, shadows.ShadowSampler, shadows.GlassMapView, shadows.GlassSampler,
            sky.Diffuse, sky.ReflectionView, sky.Sampler,
            lightShadows.MapView(0), lightShadows.MapView(1), lightShadows.MapView(2), lightShadows.Sampler,
            fog.Uniforms.Buffer, fog.Uniforms.OffsetBytes, fog.Uniforms.Size, fog.View,
            probes.ProbesBuffer, probes.ProbesBufferSize, probes.ReflectionArrayView);
    }

    /// <summary>
    /// Binds what lights a surface this frame: camera, lights, clusters, shadows, sky, fog and probes. <see cref="CullLights"/> must have
    /// run; the caller retires the group.
    /// </summary>
    internal BindGroup CreateLitSceneGroup(in LitSceneGroupKey key) =>
        _forwardShader.CreateBindGroup0(_loader.Gpu.Device, _litSceneLayout, _sceneUniforms.Buffer,
            key.Lights, key.Clusters, key.IndirectLight, key.Reflections, key.ShadowUniforms, key.ShadowMap,
            key.ShadowSampler, key.GlassMap, key.GlassSampler, key.SkyDiffuse, key.SkyReflection, key.SkySampler,
            key.LightShadows0, key.LightShadows1, key.LightShadows2, key.LightShadowSampler, key.FogUniforms, key.FogView,
            key.Probes, key.ProbeReflections,
            ubSceneOffset: _sceneUniforms.OffsetBytes, ubSceneSize: _sceneUniforms.Size,
            lightsBufferSize: key.LightsSize, clusterLightsSize: key.ClustersSize,
            ubShadowOffset: key.ShadowOffset, ubShadowSize: key.ShadowSize,
            ubFogOffset: key.FogOffset, ubFogSize: key.FogSize,
            probesBufferSize: key.ProbesSize);

    /// <summary>Draws what <paramref name="view"/> sees in the current pass.</summary>
    /// <param name="prepass">Whether the pass is the prepass rather than the lit pass.</param>
    internal void Draw(RenderPassEncoder pass, MeshletView view, MeshletPhases phases, bool prepass) =>
        _materials.DrawView(pass, view, phases, prepass ? _prepassPipelineFor : _litPipelineFor);

    private (TextureView Color, TextureView Depth) EnsureMultisampledTargets(u32 width, u32 height)
    {
        if (_msaaColorView is { } colorView && _msaaDepthView is { } depthView && _msaaSize == (width, height))
            return (colorView, depthView);

        ReleaseMultisampledTargets();
        var device = _loader.Gpu.Device;
        _msaaColor = device.CreateTexture(Descriptor("Forward+ Lit MSAA", _gBuffer.EmissiveFormat));
        _msaaDepth = device.CreateTexture(Descriptor("Forward+ Depth MSAA", MultisampledDepthFormat));
        _msaaColorView = _msaaColor.CreateView();
        _msaaDepthView = _msaaDepth.CreateView();
        _msaaSize = (width, height);
        return (_msaaColorView, _msaaDepthView);

        TextureDescriptor Descriptor(string label, TextureFormat format) => new()
        {
            Label = label,
            Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(width, height, 1),
            Format = format,
            MipLevelCount = 1,
            SampleCount = SampleCount,
        };
    }

    private void ReleaseMultisampledTargets()
    {
        if (_msaaColorView is not null) _loader.Retire(_msaaColorView);
        if (_msaaDepthView is not null) _loader.Retire(_msaaDepthView);
        if (_msaaColor is not null) _loader.Retire(_msaaColor);
        if (_msaaDepth is not null) _loader.Retire(_msaaDepth);
        (_msaaColor, _msaaColorView, _msaaDepth, _msaaDepthView) = (null, null, null, null);
    }

    public bool IsUpToDate(IPbrForwardShader forwardShader, IPbrDepthPrepassShader prepassShader,
        IClusterLightCullingShader cullShader) =>
        _forwardShader == forwardShader && _prepassShader == prepassShader && _cullShader == cullShader;

    public void Dispose()
    {
        ReleaseMultisampledTargets();
        if (_litSceneBindGroup is not null) _loader.Retire(_litSceneBindGroup);
        if (_cullBindGroup is not null) _loader.Retire(_cullBindGroup);
        (_litSceneKey, _cullKey) = (null, null);
        _loader.Retire(_prepassSceneBindGroup);
        _loader.Retire(_litPipeline);
        _loader.Retire(_litDoubleSidedPipeline);
        _loader.Retire(_prepassPipeline);
        _loader.Retire(_prepassDoubleSidedPipeline);
        _loader.Retire(_cullPipeline);
        _loader.Retire(_litSceneLayout);
        _loader.Retire(_prepassSceneLayout);
        _loader.Retire(_cullLayout);
        _clusterLights.Dispose();
        _sceneUniforms.Dispose();
        _cullUniforms.Dispose();
    }
}
