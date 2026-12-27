using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.VirtualFramebuffers;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>Puts scene, transparent layer and sky together in linear light, see <see cref="SceneMergeShader"/>.</summary>
[ExcludeFromInterception] // No per-call instrumentation in the frame's inner steps.
internal sealed class SceneMergePipeline : IDisposable
{
    private const TextureFormat ResultFormat = TextureFormat.RGBA16Float;

    private readonly ResourceManager _loader;
    private readonly ISceneMergeShader _shader;
    private readonly BindGroupLayout _layout;
    private readonly RenderPipeline _pipeline;
    private readonly AjivaBuffer<SceneMergeShader.Uniforms> _uniforms;
    private readonly RenderTexture _result;
    // Bound where the scene isn't multisampled.
    private readonly Texture _noSamples;
    private readonly TextureView _noSamplesView;
    private BindGroup? _bindGroup;
    private BindGroupKey? _bindGroupKey;

    private readonly record struct BindGroupKey(
        Buffer Exposure, TextureView Color, TextureView Accum, TextureView Reveal, TextureView Sky, Sampler SkySampler,
        TextureView Depth, TextureView SampleDepths, Buffer FogUniforms, u64 FogOffset, u64 FogSize, TextureView Fog,
        Buffer SkyDiffuse, TextureView ParticleLight);

    public SceneMergePipeline(ResourceManager loader, ISceneMergeShader shader)
    {
        (_loader, _shader) = (loader, shader);
        var device = loader.Gpu.Device;
        _layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, _layout);
        using var module = shader.CreateShaderModule(device);
        _pipeline = device.CreateRenderPipelineSync(new RenderPipelineDescriptor
        {
            Label = "Scene Merge",
            Layout = pipelineLayout,
            Vertex = new VertexState { Module = module, EntryPoint = shader.VertexEntryPoint },
            Primitive = new PrimitiveState
            {
                Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.CCW, CullMode = CullMode.Back,
            },
            Fragment = new FragmentState
            {
                Module = module,
                EntryPoint = shader.FragmentEntryPoint,
                Targets = [new ColorTargetState { Format = ResultFormat, WriteMask = ColorWriteMask.All }],
            },
        });
        _uniforms = loader.CreateBuffer<SceneMergeShader.Uniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Scene Merge Uniforms");
        _noSamples = device.CreateTexture(new TextureDescriptor
        {
            Label = "No Sample Depths",
            Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(1, 1, 1),
            Format = TextureFormat.Depth32Float,
            MipLevelCount = 1,
            SampleCount = ForwardPlusPipeline.SampleCount,
        });
        _noSamplesView = _noSamples.CreateView();
        _result = RenderTexture.Create(loader, ResultFormat, label: "Merged Scene");
    }

    /// <summary>Records the pass and returns the merged scene with the exposure applied, premultiplied by coverage.</summary>
    /// <param name="exposure">See <see cref="ExposurePipeline.State"/>.</param>
    /// <param name="fog">Drawn for this frame.</param>
    /// <param name="color">Lit opaque scene in linear light, premultiplied by coverage.</param>
    /// <param name="depth">The scene's, one per pixel.</param>
    /// <param name="sampleDepths">One per sample, where <paramref name="color"/> was resolved from several.</param>
    public TextureView Apply(CommandEncoder commands, Queue queue, SceneMergeShader.Uniforms background, SkyPipeline sky,
        FogPipeline fog, Buffer exposure, TextureView color, TextureView accum, TextureView reveal, TextureView depth,
        TextureView? sampleDepths, TextureView particleLight, bool hasParticleLight, u32 width, u32 height,
        PassTimestampWrites? timestamps)
    {
        _result.EnsureSize(width, height);
        if (!_result.TryGetTargets(out var result))
            throw new InvalidOperationException("The merged scene has no texture.");

        background.DepthSamples = sampleDepths is null ? 1u : ForwardPlusPipeline.SampleCount;
        background.ParticleLightEnabled = hasParticleLight ? 1u : 0u;
        queue.WriteBuffer(_uniforms.Buffer, _uniforms.OffsetBytes,
            new ReadOnlySpan<SceneMergeShader.Uniforms>(ref background));
        var boundSamples = sampleDepths ?? _noSamplesView;
        var key = new BindGroupKey(exposure, color, accum, reveal, sky.View, sky.Sampler, depth, boundSamples,
            fog.Uniforms.Buffer, fog.Uniforms.OffsetBytes, fog.Uniforms.Size, fog.View, sky.Diffuse, particleLight);
        if (_bindGroup is null || _bindGroupKey != key)
        {
            if (_bindGroup is not null) _loader.Retire(_bindGroup);
            _bindGroup = _shader.CreateBindGroup0(_loader.Gpu.Device, _layout, _uniforms.Buffer, exposure, color, accum,
                reveal, sky.View, sky.Sampler, depth, boundSamples, fog.Uniforms.Buffer, fog.View, sky.Diffuse,
                particleLight,
                ubOffset: _uniforms.OffsetBytes, ubSize: _uniforms.Size,
                ubFogOffset: fog.Uniforms.OffsetBytes, ubFogSize: fog.Uniforms.Size);
            _bindGroupKey = key;
        }

        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = "Scene Merge",
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = result.View, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
            ],
        });
        pass.SetPipeline(_pipeline);
        pass.SetBindGroup(0, _bindGroup);
        pass.Draw(3, 1, 0, 0);
        return result.View;
    }

    public bool IsUpToDate(ISceneMergeShader shader) => _shader == shader;

    public void Dispose()
    {
        if (_bindGroup is not null) _loader.Retire(_bindGroup);
        _bindGroupKey = null;
        _loader.Retire(_pipeline);
        _loader.Retire(_layout);
        _loader.Retire(_noSamplesView);
        _loader.Retire(_noSamples);
        _uniforms.Dispose();
        _result.Release();
    }
}
