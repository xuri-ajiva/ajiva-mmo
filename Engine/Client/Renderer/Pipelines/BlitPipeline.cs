using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>
/// Fullscreen 1:1 copy pass (<see cref="BlitShader"/>) for presenting a finished scene texture onto a surface whose
/// preferred <see cref="TextureFormat"/> differs from the scene texture's format.
/// </summary>
public sealed class BlitPipeline : IDisposable
{
    private readonly ResourceManager _loader;
    private readonly IBlitShader _shader;
    private readonly TextureFormat _targetFormat;
    private readonly BindGroupLayout _layout;
    private readonly RenderPipeline _pipeline;
    private BindGroup? _bindGroup;
    private TextureView? _boundSource;

    public BlitPipeline(ResourceManager loader, IBlitShader shader, TextureFormat targetFormat)
    {
        (_loader, _shader, _targetFormat) = (loader, shader, targetFormat);
        var device = loader.Gpu.Device;
        _layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, _layout);
        using var module = shader.CreateShaderModule(device);
        _pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = $"BlitPipeline ({targetFormat})",
            Layout = pipelineLayout,
            Vertex = new VertexState { Module = module, EntryPoint = shader.VertexEntryPoint },
            Primitive = new PrimitiveState
            {
                Topology = PrimitiveTopology.TriangleList,
                FrontFace = FrontFace.CCW,
                CullMode = CullMode.Back,
            },
            Fragment = new FragmentState
            {
                Module = module,
                EntryPoint = shader.FragmentEntryPoint,
                Targets = [new ColorTargetState { Format = targetFormat, WriteMask = ColorWriteMask.All }],
            },
        });
    }

    /// <summary>Records a 1:1 blit from <paramref name="source"/> into <paramref name="target"/>.</summary>
    public void Apply(CommandEncoder commands, TextureView source, TextureView target)
    {
        if (_bindGroup is null || !ReferenceEquals(_boundSource, source))
        {
            if (_bindGroup is not null) _loader.Retire(_bindGroup);
            _bindGroup = _shader.CreateBindGroup0(_loader.Gpu.Device, _layout, source);
            _boundSource = source;
        }

        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "BlitPass",
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = target, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
            ],
        });
        pass.SetPipeline(_pipeline);
        pass.SetBindGroup(0, _bindGroup);
        pass.Draw(3, 1, 0, 0);
    }

    public bool IsUpToDate(IBlitShader shader, TextureFormat targetFormat) =>
        _shader == shader && _targetFormat == targetFormat;

    public void Dispose()
    {
        if (_bindGroup is not null) _loader.Retire(_bindGroup);
        _boundSource = null;
        _loader.Retire(_pipeline);
        _loader.Retire(_layout);
    }
}
