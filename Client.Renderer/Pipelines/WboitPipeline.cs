using Client.Renderer.Resources;
using Client.Renderer.VirtualFramebuffers;
using Client.Wgsl;
using WebGpuSharp;

namespace Client.Renderer.Pipelines;

/// <summary>
/// Draws transparent meshes, lit by <see cref="PbrForwardShader"/> like opaque ones, in any order: one target sums up
/// weighted colors, the other multiplies what each surface lets through, and the compositor puts the average over the
/// opaque scene (weighted blended order-independent transparency).
/// </summary>
/// <remarks>Single-sampled, against the G-buffer's depth.</remarks>
internal sealed class WboitPipeline : IDisposable
{
    private readonly ResourceManager _loader;
    private readonly PbrPipeline _materials;
    private readonly ForwardPlusPipeline _lighting;
    private readonly GBuffer _gBuffer;
    private readonly RenderPipeline _pipeline, _doubleSidedPipeline;
    private BindGroup? _sceneGroup;
    private ForwardPlusPipeline.LitSceneGroupKey? _sceneGroupKey;

    /// <param name="shader">The shader <paramref name="lighting"/> was made with.</param>
    public WboitPipeline(ResourceManager loader, IPbrForwardShader shader, PbrPipeline materials,
        ForwardPlusPipeline lighting, GBuffer gBuffer)
    {
        _loader = loader;
        _materials = materials;
        _lighting = lighting;
        _gBuffer = gBuffer;
        var device = loader.Gpu.Device;
        using var layout = shader.CreatePipelineLayout(device, lighting.LitSceneLayout, materials.SceneDataLayout,
            materials.TextureLayout);
        using var module = shader.CreateShaderModule(device);
        _pipeline = Create("WBOIT", CullMode.Back);
        _doubleSidedPipeline = Create("WBOIT_DoubleSided", CullMode.None);

        RenderPipeline Create(string label, CullMode cullMode)
        {
            var add = new BlendComponent
                { SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One, Operation = BlendOperation.Add };
            var letThrough = new BlendComponent
                { SrcFactor = BlendFactor.Zero, DstFactor = BlendFactor.OneMinusSrc, Operation = BlendOperation.Add };
            return device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = layout,
                Vertex = new VertexState { Module = module, EntryPoint = shader.VertexEntryPoint },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.CCW, CullMode = cullMode,
                },
                DepthStencil = new DepthStencilState
                {
                    Format = gBuffer.DepthStencilFormat,
                    DepthCompare = CompareFunction.GreaterEqual,
                    DepthWriteEnabled = OptionalBool.False,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                },
                Fragment = new FragmentState
                {
                    Module = module,
                    EntryPoint = shader.FragmentEntryPoint,
                    Targets =
                    [
                        new ColorTargetState
                        {
                            Format = gBuffer.AccumChannelFormat, WriteMask = ColorWriteMask.All,
                            Blend = new BlendState { Color = add, Alpha = add },
                        },
                        new ColorTargetState
                        {
                            Format = gBuffer.RevealChannelFormat, WriteMask = ColorWriteMask.Red,
                            Blend = new BlendState { Color = letThrough, Alpha = add },
                        },
                    ],
                },
            });
        }
    }

    /// <summary>
    /// Records drawing what <paramref name="view"/> sees, or clearing the targets if that is nothing. Does nothing while
    /// the G-buffer has no size.
    /// </summary>
    /// <param name="shadows">Prepared for this frame, with its cascades rendered.</param>
    /// <param name="fog">Drawn for this frame.</param>
    public void Draw(CommandEncoder commands, MeshletView view, SunShadowPipeline shadows, SkyPipeline sky,
        LightShadowPipeline lightShadows, FogPipeline fog, ProbePipeline probes, ReflectionPipeline reflections,
        PassTimestampWrites? timestamps)
    {
        if (!_gBuffer.TryGetAlphaBlendViews(out _, out var accum, out var reveal, out var depth)) return;

        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "WBOIT",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment
                {
                    View = accum.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0),
                },
                new RenderPassColorAttachment
                {
                    View = reveal.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(1, 0, 0, 0),
                },
            ],
            DepthStencilAttachment = new RenderPassDepthStencilAttachment
            {
                View = depth.View, DepthReadOnly = true, StencilReadOnly = true,
            },
        });
        if (!view.Drawable) return;

        // Transparent surfaces don't use the indirect light, so any texture will do. The screen shows what is
        // behind them, not what they mirror.
        var key = _lighting.GetLitSceneGroupKey(_loader.DefaultTexture.View, reflections.None, shadows, sky, lightShadows, fog, probes);
        if (_sceneGroup is null || _sceneGroupKey != key)
        {
            if (_sceneGroup is not null) _loader.Retire(_sceneGroup);
            _sceneGroup = _lighting.CreateLitSceneGroup(key);
            _sceneGroupKey = key;
        }

        pass.SetBindGroup(0, _sceneGroup);
        _materials.DrawView(pass, view, MeshletPhases.Early,
            bucket => bucket.DoubleSided ? _doubleSidedPipeline : _pipeline);
    }

    public void Dispose()
    {
        if (_sceneGroup is not null) _loader.Retire(_sceneGroup);
        _sceneGroupKey = null;
        _loader.Retire(_pipeline);
        _loader.Retire(_doubleSidedPipeline);
    }
}
