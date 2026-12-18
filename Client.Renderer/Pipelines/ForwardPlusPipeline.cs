using System.Numerics;
using System.Runtime.InteropServices;
using Client.Renderer.PbrRenderer;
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
/// <item>a prepass, one sample per pixel, writes the G-buffer's depth, normals and ids
/// (<see cref="PbrDepthPrepassShader"/>);
/// transparency, gizmos and picking test against those, as they do after the deferred G-buffer pass;</item>
/// <item>a compute pass sorts the lights into view clusters (<see cref="ClusterLightCullingShader"/>);</item>
/// <item>the caller renders the sun's shadow cascades (<see cref="SunShadowPipeline"/>);</item>
/// <item>between these and the lit pass, the caller computes ambient occlusion and indirect light from the prepass
/// (<see cref="IndirectLightPipeline"/>);</item>
/// <item>a multisampled pass with its own depth draws each mesh lit by its cluster's lights
/// (<see cref="PbrForwardShader"/>) and resolves into the G-buffer's lit-color target.</item>
/// </list>
/// </summary>
/// <remarks>
/// Material bind groups come from <see cref="PbrPipeline.RecreateMaterialBindGroup"/>; both render pipelines are built
/// with the same group layouts, so they bind here unchanged.
/// </remarks>
public sealed class ForwardPlusPipeline : IDisposable
{
    /// <summary>Screen tiles across, tiles down, and depth slices.</summary>
    public static readonly uvec3 ClusterCounts = new(16, 9, 24);

    /// <summary>Samples per pixel of the lit pass; <c>sampleCount</c> in <see cref="PbrForwardShader"/>.</summary>
    public const u32 SampleCount = 4;

    /// <summary>u32 entries per cluster in the light list buffer; <c>clusterStride</c> in both shaders.</summary>
    private const u32 ClusterStride = 64;

    /// <summary>
    /// The view depths the slices span, in metres. Points nearer fall into the first slice, further ones into the
    /// last; the camera's own near and far planes (0.01 and 100 km) would waste most slices on nothing.
    /// </summary>
    private const f32 SliceNear = 0.1f, SliceFar = 400f;

    private const u32 CullWorkgroupSize = 64;
    private const TextureFormat MultisampledDepthFormat = TextureFormat.Depth32Float;

    private static u32 ClusterTotal => ClusterCounts.x * ClusterCounts.y * ClusterCounts.z;
    private static u64 ClusterLightsBytes => (u64)ClusterTotal * ClusterStride * sizeof(u32);

    private readonly ResourceManager _loader;
    private readonly GBuffer _gBuffer;
    private readonly IPbrForwardShader _forwardShader;
    private readonly IPbrDepthPrepassShader _prepassShader;
    private readonly IClusterLightCullingShader _cullShader;

    private readonly RenderPipeline _litPipeline;
    private readonly RenderPipeline _litDoubleSidedPipeline; // Same, without back-face culling
    private readonly RenderPipeline _prepassPipeline;
    private readonly RenderPipeline _prepassDoubleSidedPipeline;
    private RenderPipeline? _boundPipeline;
    private readonly ComputePipeline _cullPipeline;
    private readonly BindGroupLayout _litSceneLayout;
    private readonly BindGroupLayout _prepassSceneLayout;
    private readonly BindGroupLayout _cullLayout;

    private readonly AjivaBuffer<PbrForwardShader.SceneUniform> _sceneUniforms;
    private readonly AjivaBuffer<ClusterLightCullingShader.CullUniforms> _cullUniforms;
    private readonly Buffer _clusterLights;
    private readonly BindGroup _prepassSceneBindGroup;

    private BindGroup? _litSceneBindGroup;
    private BindGroup? _cullBindGroup;
    private Buffer? _lights;
    private u64 _lightsSize;

    // The lit pass's own multisampled color and depth; both are thrown away after the color is resolved.
    private Texture? _msaaColor;
    private TextureView? _msaaColorView;
    private Texture? _msaaDepth;
    private TextureView? _msaaDepthView;
    private (u32 Width, u32 Height) _msaaSize;

    /// <param name="materials">Supplies the material and texture group layouts (groups 1 and 2).</param>
    public ForwardPlusPipeline(ResourceManager loader, IPbrForwardShader forwardShader,
        IPbrDepthPrepassShader prepassShader, IClusterLightCullingShader cullShader, PbrPipeline materials,
        GBuffer gBuffer)
    {
        _loader = loader;
        _gBuffer = gBuffer;
        _forwardShader = forwardShader;
        _prepassShader = prepassShader;
        _cullShader = cullShader;
        var device = loader.Gpu.Device;

        _litSceneLayout = forwardShader.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0);
        _prepassSceneLayout = prepassShader.CreateBindGroupLayout0(device);
        _cullLayout = cullShader.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0);
        using var litLayout =
            forwardShader.CreatePipelineLayout(device, _litSceneLayout, materials.MaterialLayout, materials.TextureLayout);
        using var prepassLayout = prepassShader.CreatePipelineLayout(device, _prepassSceneLayout,
            materials.MaterialLayout, materials.TextureLayout);
        using var cullPipelineLayout = cullShader.CreatePipelineLayout(device, _cullLayout);

        using var litModule = forwardShader.CreateShaderModule(device);
        using var prepassModule = prepassShader.CreateShaderModule(device);
        using var cullModule = cullShader.CreateShaderModule(device);

        var litTarget = new ColorTargetState { Format = gBuffer.EmissiveFormat, WriteMask = ColorWriteMask.All };
        ColorTargetState[] prepassTargets =
        [
            new() { Format = gBuffer.WorldNormalFormat, WriteMask = ColorWriteMask.All },
            new() { Format = gBuffer.ObjectAndInstanceIdFormat, WriteMask = ColorWriteMask.All },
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
        _cullPipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Label = "ClusterLightCulling",
            Layout = cullPipelineLayout,
            Compute = new ComputeState { Module = cullModule, EntryPoint = cullShader.ComputeEntryPoint },
        });

        _sceneUniforms = loader.CreateBuffer<PbrForwardShader.SceneUniform>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Forward+ Scene Uniforms");
        _cullUniforms = loader.CreateBuffer<ClusterLightCullingShader.CullUniforms>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Forward+ Cull Uniforms");
        _clusterLights = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Forward+ Cluster Lights",
            Usage = BufferUsage.Storage,
            Size = ClusterLightsBytes,
        });
        _prepassSceneBindGroup = prepassShader.CreateBindGroup0(device, _prepassSceneLayout, _sceneUniforms.Buffer,
            ubSceneOffset: _sceneUniforms.OffsetBytes, ubSceneSize: _sceneUniforms.Size);

        RenderPipeline CreateRenderPipeline(string label, CullMode cullMode, PipelineLayout layout,
            (ShaderModule Module, string Vertex, string Fragment) shader, ColorTargetState[] targets,
            TextureFormat depthFormat, u32 sampleCount) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = layout,
                Vertex = new VertexState
                {
                    Module = shader.Module,
                    EntryPoint = shader.Vertex,
                    Buffers = forwardShader.GetVertexBufferLayout(VertexStepMode.Vertex, VertexStepMode.Instance),
                },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList,
                    FrontFace = FrontFace.CCW,
                    CullMode = cullMode,
                },
                DepthStencil = new DepthStencilState
                {
                    Format = depthFormat,
                    DepthCompare = CompareFunction.LessEqual,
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

    /// <summary>Writes this frame's camera and light uniforms and sorts the lights into clusters.</summary>
    /// <param name="lights">Holds <paramref name="lightCount"/> <see cref="PbrDeferredLightingShader.LightData"/>.</param>
    public void CullLights(Queue queue, Matrix4x4 view, Matrix4x4 projection, Vector3 cameraPosition, f32 time,
        Vector3 ambientColor, Extent3D viewport, Buffer lights, u32 lightCount, PassTimestampWrites? timestamps)
    {
        var scene = new PbrForwardShader.SceneUniform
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
        };
        queue.WriteBuffer(_sceneUniforms.Buffer, _sceneUniforms.OffsetBytes,
            new ReadOnlySpan<PbrForwardShader.SceneUniform>(ref scene));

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

        var lightsSize = (u64)Marshal.SizeOf<PbrDeferredLightingShader.LightData>() * lightCount;
        (_lights, _lightsSize) = (lights, lightsSize);
        if (_cullBindGroup is not null) _loader.Retire(_cullBindGroup);
        _cullBindGroup = _cullShader.CreateBindGroup0(_loader.Gpu.Device, _cullLayout, _cullUniforms.Buffer, lights,
            _clusterLights, ubCullOffset: _cullUniforms.OffsetBytes, ubCullSize: _cullUniforms.Size,
            lightsBufferSize: lightsSize, clusterLightsSize: ClusterLightsBytes);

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

    /// <summary>Begins the prepass, or returns false while the G-buffer has no size.</summary>
    internal bool TryBeginPrepass(CommandEncoder commands, PassTimestampWrites? timestamps, out RenderPassEncoder pass)
    {
        if (!_gBuffer.TryGetForwardPassViews(out _, out var normal, out var objectId, out var depth))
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
                    View = normal.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0),
                },
                new RenderPassColorAttachment
                {
                    View = objectId.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0),
                },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depth.View,
                DepthLoadOp = LoadOp.Clear,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 1.0f,
                // The depth format has no stencil aspect, so the stencil load and store ops stay undefined.
                StencilReadOnly = true,
            },
        });
        pass.SetPipeline(_prepassPipeline);
        _boundPipeline = _prepassPipeline;
        pass.SetBindGroup(0, _prepassSceneBindGroup);
        return true;
    }

    /// <summary>
    /// Begins the multisampled lit pass, which resolves into the lit-color target, or returns false while the G-buffer
    /// has no size or <see cref="CullLights"/> hasn't run.
    /// </summary>
    /// <param name="indirectLight">This frame's <see cref="IndirectLightPipeline"/> result.</param>
    /// <param name="shadows">Prepared for this frame, with its cascades rendered.</param>
    internal bool TryBeginLitPass(CommandEncoder commands, TextureView indirectLight, SunShadowPipeline shadows,
        PassTimestampWrites? timestamps, out RenderPassEncoder pass)
    {
        if (!_gBuffer.TryGetForwardPassViews(out var color, out _, out _, out _) || _lights is null)
        {
            pass = default;
            return false;
        }

        if (_litSceneBindGroup is not null) _loader.Retire(_litSceneBindGroup);
        _litSceneBindGroup = _forwardShader.CreateBindGroup0(_loader.Gpu.Device, _litSceneLayout, _sceneUniforms.Buffer,
            _lights, _clusterLights, indirectLight, shadows.ReceiverUniforms.Buffer, shadows.MapView,
            shadows.ShadowSampler, ubSceneOffset: _sceneUniforms.OffsetBytes, ubSceneSize: _sceneUniforms.Size,
            lightsBufferSize: _lightsSize, clusterLightsSize: ClusterLightsBytes,
            ubShadowOffset: shadows.ReceiverUniforms.OffsetBytes, ubShadowSize: shadows.ReceiverUniforms.Size);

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
                DepthStoreOp = StoreOp.Discard,
                DepthClearValue = 1.0f,
                StencilReadOnly = true,
            },
        });
        pass.SetPipeline(_litPipeline);
        _boundPipeline = _litPipeline;
        pass.SetBindGroup(0, _litSceneBindGroup);
        return true;
    }

    /// <summary>Draws one mesh's instances in the current pass; its material bind groups must be current.</summary>
    /// <param name="prepass">Whether the pass is the prepass rather than the lit pass.</param>
    public void DrawMesh(RenderPassEncoder pass, PbrInstancedMeshBuffer instance, bool prepass)
    {
        if (instance.InstanceInfos.Length == 0) return;

        var (vertexBuffer, indexBuffer, instanceBuffer, textureBindGroup, materialBindGroup, instances) = instance;
        if (textureBindGroup is null || materialBindGroup is null || instanceBuffer is null)
        {
            _loader.Logger.LogWarning("Mesh has no material bind groups or instance buffer; skipped.");
            return;
        }

        // Each pair shares one layout, so the bound groups stay valid across the switch.
        var pipeline = (prepass, instance.DoubleSided) switch
        {
            (true, false) => _prepassPipeline,
            (true, true) => _prepassDoubleSidedPipeline,
            (false, false) => _litPipeline,
            (false, true) => _litDoubleSidedPipeline,
        };
        if (!ReferenceEquals(pipeline, _boundPipeline))
        {
            pass.SetPipeline(pipeline);
            _boundPipeline = pipeline;
        }

        pass.SetBindGroup(1, materialBindGroup);
        pass.SetBindGroup(2, textureBindGroup);
        pass.SetVertexBuffer(0, vertexBuffer.Buffer, vertexBuffer.OffsetBytes, vertexBuffer.Size);
        pass.SetVertexBuffer(1, instanceBuffer.Buffer, instanceBuffer.OffsetBytes, instanceBuffer.Size);
        indexBuffer.Bind(pass);
        pass.DrawIndexed(indexBuffer.Count, (u32)instances.Count, 0, 0, 0);
    }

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
            Usage = TextureUsage.RenderAttachment,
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
        _loader.Retire(_prepassSceneBindGroup);
        _loader.Retire(_litPipeline);
        _loader.Retire(_litDoubleSidedPipeline);
        _loader.Retire(_prepassPipeline);
        _loader.Retire(_prepassDoubleSidedPipeline);
        _loader.Retire(_cullPipeline);
        _loader.Retire(_litSceneLayout);
        _loader.Retire(_prepassSceneLayout);
        _loader.Retire(_cullLayout);
        _loader.Retire(_clusterLights);
        _sceneUniforms.Dispose();
        _cullUniforms.Dispose();
    }
}
