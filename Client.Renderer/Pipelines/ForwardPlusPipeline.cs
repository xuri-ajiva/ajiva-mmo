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
/// Forward+ opaque rendering: a compute pass sorts the lights into view clusters
/// (<see cref="ClusterLightCullingShader"/>), then one pass draws each mesh lit by its clusters' lights
/// (<see cref="PbrForwardShader"/>). Writes into the G-buffer's lit-color, id and depth targets, so transparency,
/// gizmos, picking and the compositor work as they do after deferred lighting.
/// </summary>
/// <remarks>
/// Material bind groups come from <see cref="PbrPipeline.RecreateMaterialBindGroup"/>; this pipeline is built with
/// the same group layouts, so they bind here unchanged.
/// </remarks>
public sealed class ForwardPlusPipeline : IDisposable
{
    /// <summary>Screen tiles across, tiles down, and depth slices.</summary>
    public static readonly uvec3 ClusterCounts = new(16, 9, 24);

    /// <summary>u32 entries per cluster in the light list buffer; <c>clusterStride</c> in both shaders.</summary>
    private const u32 ClusterStride = 64;

    /// <summary>
    /// The view depths the slices span, in metres. Points nearer fall into the first slice, further ones into the
    /// last; the camera's own near and far planes (0.01 and 100 km) would waste most slices on nothing.
    /// </summary>
    private const f32 SliceNear = 0.1f, SliceFar = 400f;

    private const u32 CullWorkgroupSize = 64;

    private static u32 ClusterTotal => ClusterCounts.x * ClusterCounts.y * ClusterCounts.z;
    private static u64 ClusterLightsBytes => (u64)ClusterTotal * ClusterStride * sizeof(u32);

    private readonly ResourceManager _loader;
    private readonly GBuffer _gBuffer;
    private readonly IPbrForwardShader _forwardShader;
    private readonly IClusterLightCullingShader _cullShader;

    private readonly RenderPipeline _pipeline;
    private readonly RenderPipeline _doubleSidedPipeline; // Same, without back-face culling
    private RenderPipeline? _boundPipeline;
    private readonly ComputePipeline _cullPipeline;
    private readonly BindGroupLayout _sceneLayout;
    private readonly BindGroupLayout _cullLayout;

    private readonly AjivaBuffer<PbrForwardShader.SceneUniform> _sceneUniforms;
    private readonly AjivaBuffer<ClusterLightCullingShader.CullUniforms> _cullUniforms;
    private readonly Buffer _clusterLights;

    private BindGroup? _sceneBindGroup;
    private BindGroup? _cullBindGroup;

    private ForwardPlusPipeline(ResourceManager loader, GBuffer gBuffer, IPbrForwardShader forwardShader,
        IClusterLightCullingShader cullShader, RenderPipeline pipeline, RenderPipeline doubleSidedPipeline,
        ComputePipeline cullPipeline, BindGroupLayout sceneLayout, BindGroupLayout cullLayout,
        AjivaBuffer<PbrForwardShader.SceneUniform> sceneUniforms,
        AjivaBuffer<ClusterLightCullingShader.CullUniforms> cullUniforms, Buffer clusterLights)
    {
        _loader = loader;
        _gBuffer = gBuffer;
        _forwardShader = forwardShader;
        _cullShader = cullShader;
        _pipeline = pipeline;
        _doubleSidedPipeline = doubleSidedPipeline;
        _cullPipeline = cullPipeline;
        _sceneLayout = sceneLayout;
        _cullLayout = cullLayout;
        _sceneUniforms = sceneUniforms;
        _cullUniforms = cullUniforms;
        _clusterLights = clusterLights;
    }

    /// <param name="materials">Supplies the material and texture group layouts (groups 1 and 2).</param>
    public static ForwardPlusPipeline Create(ResourceManager loader, IPbrForwardShader forwardShader,
        IClusterLightCullingShader cullShader, PbrPipeline materials, GBuffer gBuffer)
    {
        var device = loader.Gpu.Device;

        var sceneLayout = forwardShader.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0);
        using var forwardLayout =
            forwardShader.CreatePipelineLayout(device, sceneLayout, materials.MaterialLayout, materials.TextureLayout);
        var cullLayout = cullShader.CreateBindGroupLayout0(device, lightsBufferMinSize: 0, clusterLightsMinSize: 0);
        using var cullPipelineLayout = cullShader.CreatePipelineLayout(device, cullLayout);

        using var forwardModule = forwardShader.CreateShaderModule(device);
        using var cullModule = cullShader.CreateShaderModule(device);

        var pipeline = CreateForwardPipeline("PBR_ForwardPlus", CullMode.Back);
        var doubleSidedPipeline = CreateForwardPipeline("PBR_ForwardPlus_DoubleSided", CullMode.None);
        var cullPipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Label = "ClusterLightCulling",
            Layout = cullPipelineLayout,
            Compute = new ComputeState { Module = cullModule, EntryPoint = cullShader.ComputeEntryPoint },
        });

        var sceneUniforms = loader.CreateBuffer<PbrForwardShader.SceneUniform>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Forward+ Scene Uniforms");
        var cullUniforms = loader.CreateBuffer<ClusterLightCullingShader.CullUniforms>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Forward+ Cull Uniforms");
        var clusterLights = device.CreateBuffer(new BufferDescriptor
        {
            Label = "Forward+ Cluster Lights",
            Usage = BufferUsage.Storage,
            Size = ClusterLightsBytes,
        });

        return new ForwardPlusPipeline(loader, gBuffer, forwardShader, cullShader, pipeline, doubleSidedPipeline,
            cullPipeline, sceneLayout, cullLayout, sceneUniforms, cullUniforms, clusterLights);

        RenderPipeline CreateForwardPipeline(string label, CullMode cullMode) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = forwardLayout,
                Vertex = new VertexState
                {
                    Module = forwardModule,
                    EntryPoint = forwardShader.VertexEntryPoint,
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
                    Format = gBuffer.DepthStencilFormat,
                    DepthCompare = CompareFunction.LessEqual,
                    DepthWriteEnabled = OptionalBool.True,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                },
                Fragment = new FragmentState
                {
                    Module = forwardModule,
                    EntryPoint = forwardShader.FragmentEntryPoint,
                    Targets = forwardShader.ColorTarget(
                        color: new ColorTargetState { Format = gBuffer.EmissiveFormat, WriteMask = ColorWriteMask.All },
                        objectAndInstanceId: new ColorTargetState
                            { Format = gBuffer.ObjectAndInstanceIdFormat, WriteMask = ColorWriteMask.All }),
                },
            });
    }

    /// <summary>Writes this frame's camera and light uniforms and sorts the lights into clusters.</summary>
    /// <param name="lights">Holds <paramref name="lightCount"/> <see cref="PbrDeferredLightingShader.LightData"/>.</param>
    public void CullLights(Queue queue, Matrix4x4 view, Matrix4x4 projection, Vector3 cameraPosition, f32 time,
        Vector3 ambientColor, Extent3D viewport, Buffer lights, u32 lightCount)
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
        if (_sceneBindGroup is not null) _loader.Retire(_sceneBindGroup);
        if (_cullBindGroup is not null) _loader.Retire(_cullBindGroup);
        _sceneBindGroup = _forwardShader.CreateBindGroup0(_loader.Gpu.Device, _sceneLayout, _sceneUniforms.Buffer,
            lights, _clusterLights, ubSceneOffset: _sceneUniforms.OffsetBytes, ubSceneSize: _sceneUniforms.Size,
            lightsBufferSize: lightsSize, clusterLightsSize: ClusterLightsBytes);
        _cullBindGroup = _cullShader.CreateBindGroup0(_loader.Gpu.Device, _cullLayout, _cullUniforms.Buffer, lights,
            _clusterLights, ubCullOffset: _cullUniforms.OffsetBytes, ubCullSize: _cullUniforms.Size,
            lightsBufferSize: lightsSize, clusterLightsSize: ClusterLightsBytes);

        using var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
            { Label = "ClusterLightCulling" });
        using (var pass = commands.BeginComputePass(new ComputePassDescriptor { Label = "ClusterLightCulling" }))
        {
            pass.SetPipeline(_cullPipeline);
            pass.SetBindGroup(0, _cullBindGroup);
            pass.DispatchWorkgroups((ClusterTotal + CullWorkgroupSize - 1) / CullWorkgroupSize, 1, 1);
        }

        commands.FinishAndSubmit(queue);
    }

    /// <summary>Begins the opaque pass, or returns false while the G-buffer has no size.</summary>
    internal bool TryBeginPass(CommandEncoder commands, out RenderPassEncoder pass)
    {
        if (!_gBuffer.TryGetForwardPassViews(out var color, out var objectId, out var depth) || _sceneBindGroup is null)
        {
            pass = default;
            return false;
        }

        pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "PBR_ForwardPlus_Pass",
            ColorAttachments =
            [
                new RenderPassColorAttachment
                    { View = color.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0) },
                new RenderPassColorAttachment
                    { View = objectId.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0) },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depth.View,
                DepthLoadOp = LoadOp.Clear,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 1.0f,
                DepthReadOnly = false,
                // The depth format has no stencil aspect, so the stencil load and store ops stay undefined.
                StencilReadOnly = true,
            },
        });
        pass.SetPipeline(_pipeline);
        _boundPipeline = _pipeline;
        pass.SetBindGroup(0, _sceneBindGroup);
        return true;
    }

    /// <summary>Draws one mesh's instances; its material bind groups must be current.</summary>
    public void DrawMesh(RenderPassEncoder pass, PbrInstancedMeshBuffer instance)
    {
        if (instance.InstanceInfos.Length == 0) return;

        var (vertexBuffer, indexBuffer, instanceBuffer, textureBindGroup, materialBindGroup, instances) = instance;
        if (textureBindGroup is null || materialBindGroup is null || instanceBuffer is null)
        {
            _loader.Logger.LogWarning("Mesh has no material bind groups or instance buffer; skipped.");
            return;
        }

        // Both pipelines share one layout, so the bound groups stay valid across the switch.
        var pipeline = instance.DoubleSided ? _doubleSidedPipeline : _pipeline;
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

    public bool IsUpToDate(IPbrForwardShader forwardShader, IClusterLightCullingShader cullShader) =>
        _forwardShader == forwardShader && _cullShader == cullShader;

    public void Dispose()
    {
        if (_sceneBindGroup is not null) _loader.Retire(_sceneBindGroup);
        if (_cullBindGroup is not null) _loader.Retire(_cullBindGroup);
        _loader.Retire(_pipeline);
        _loader.Retire(_doubleSidedPipeline);
        _loader.Retire(_cullPipeline);
        _loader.Retire(_sceneLayout);
        _loader.Retire(_cullLayout);
        _loader.Retire(_clusterLights);
        _sceneUniforms.Dispose();
        _cullUniforms.Dispose();
    }
}
