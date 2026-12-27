using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.VirtualFramebuffers;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>Draws <see cref="DebugLines"/> over the scene, after the gizmos.</summary>
internal sealed class DebugLinePipeline : IDisposable
{
    private readonly ResourceManager _loader;
    private readonly GBuffer _gBuffer;
    private readonly IDebugLineShader _shader;
    private readonly RenderPipeline _pipeline;
    private readonly BindGroupLayout _layout;
    private readonly AjivaBuffer<DebugLineShader.SceneUniform> _uniforms;
    private readonly GpuScratchBuffer _vertices;
    private BindGroup? _bindGroup;
    private TextureView? _boundDepth;

    public DebugLinePipeline(ResourceManager loader, IDebugLineShader shader, GBuffer gBuffer)
    {
        (_loader, _shader, _gBuffer) = (loader, shader, gBuffer);
        var device = loader.Gpu.Device;
        _layout = shader.CreateBindGroupLayout0(device);
        _uniforms = loader.CreateBuffer<DebugLineShader.SceneUniform>(BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Debug Line Uniforms");
        _vertices = new GpuScratchBuffer(loader, "Debug Lines", BufferUsage.Vertex | BufferUsage.CopyDst);
        using var pipelineLayout = shader.CreatePipelineLayout(device, _layout);
        using var module = shader.CreateShaderModule(device);
        _pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = "DebugLinePipeline",
            Layout = pipelineLayout,
            Vertex = new VertexState
            {
                Module = module, EntryPoint = shader.VertexEntryPoint, Buffers = shader.GetVertexBufferLayout(VertexStepMode.Vertex),
            },
            Primitive = new PrimitiveState { Topology = PrimitiveTopology.LineList },
            Fragment = new FragmentState
            {
                Module = module,
                EntryPoint = shader.FragmentEntryPoint,
                Targets =
                [
                    new ColorTargetState
                    {
                        Format = gBuffer.OverlayChannelFormat,
                        Blend = new BlendState { Color = Over, Alpha = Over },
                        WriteMask = ColorWriteMask.All,
                    },
                ],
            },
        });
    }

    /// <summary>The overlay's colors are multiplied with their alpha.</summary>
    private static BlendComponent Over => new()
    {
        Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha,
    };

    public void Draw(CommandEncoder commands, Queue queue, DebugLines lines, in CameraView view, Extent3D viewport)
    {
        if (lines.Count == 0 || !_gBuffer.TryGetOverlayPass(out var overlay, out _) ||
            !_gBuffer.TryGetCompositorOutputView(out _, out _, out _, out _, out _, out var depth)) return;

        var uniforms = new DebugLineShader.SceneUniform { ViewRef = view.ViewMatrix, ProjectionRef = view.ProjectionMatrix };
        queue.WriteBuffer(_uniforms.Buffer, _uniforms.OffsetBytes, new ReadOnlySpan<DebugLineShader.SceneUniform>(ref uniforms));
        ReadOnlySpan<LineVertex> vertices = CollectionsMarshal.AsSpan(lines.Vertices);
        var bytes = (u64)vertices.Length * (u64)Unsafe.SizeOf<LineVertex>();
        var buffer = _vertices.Ensure(bytes);
        queue.WriteBuffer(buffer, 0, vertices);

        if (_bindGroup is null || _boundDepth != depth.DepthOnlyView)
        {
            if (_bindGroup is not null) _loader.Retire(_bindGroup);
            _boundDepth = depth.DepthOnlyView;
            _bindGroup = _shader.CreateBindGroup0(_loader.Gpu.Device, _layout, _uniforms.Buffer, _boundDepth, ubSceneSize: _uniforms.Size);
        }

        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Debug Lines",
            ColorAttachments = [new RenderPassColorAttachment { View = overlay.View, LoadOp = LoadOp.Load, StoreOp = StoreOp.Store }],
        });
        pass.SetViewport(0, 0, viewport.Width, viewport.Height, 0, 1);
        pass.SetPipeline(_pipeline);
        pass.SetBindGroup(0, _bindGroup);
        pass.SetVertexBuffer(0, buffer, 0, bytes);
        pass.Draw((u32)vertices.Length, 1, 0, 0);
    }

    public bool IsUpToDate(IDebugLineShader shader) => _shader == shader;

    public void Dispose()
    {
        if (_bindGroup is not null) _loader.Retire(_bindGroup);
        _loader.Retire(_pipeline);
        _loader.Retire(_layout);
        _uniforms.Dispose();
        _vertices.Dispose();
    }
}
