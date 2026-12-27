using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

internal readonly record struct BlurShaders(IBlurDownShader Down, IBlurUpShader Up)
{
    public static BlurShaders From(IShaderManager shaders) =>
        new(shaders.GetCurrentShader<IBlurDownShader>(), shaders.GetCurrentShader<IBlurUpShader>());
}

/// <param name="Levels">
/// How often the image is halved (may be fractional to smoothly blend the coarsest level across resolutions).
/// </param>
/// <param name="Spread">
/// What a level takes from the next coarser one, from 0 to 1. At 1 only the coarsest counts, a plain wide blur; below,
/// the result is a sum of narrow and wide blurs.
/// </param>
/// <param name="Damping">
/// How much less a bright pixel counts than its neighbours, so that single bright ones don't flicker; 0 for a true average.
/// </param>
/// <param name="Threshold">Linear brightness above which pixels contribute; 0 blurs the whole image.</param>
/// <param name="Knee">Soft transition width around <paramref name="Threshold"/> as a fraction of it.</param>
internal readonly record struct BlurSettings(f32 Levels, f32 Spread, f32 Damping = 0, f32 Threshold = 0, f32 Knee = 0.5f);

/// <summary>
/// Blurs an image by halving it a few times (<see cref="BlurDownShader"/>) and coming back up
/// (<see cref="BlurUpShader"/>), so a wide blur costs hardly more than a narrow one.
/// </summary>
[ExcludeFromInterception] // No per-call instrumentation in the frame's inner steps.
internal sealed class BlurChain : IDisposable
{
    public const i32 MostLevels = 10;

    private readonly ResourceManager _loader;
    private readonly BlurShaders _shaders;
    private readonly string _label;
    private readonly LevelTexture _levels;
    private readonly BindGroupLayout _downLayout, _upLayout;
    private readonly RenderPipeline _downPipeline, _upPipeline;
    private readonly AjivaBuffer<BlurDownShader.DownUniforms> _firstUniforms, _laterUniforms;
    private BindGroup[] _downGroups = []; // One per level it fills; the first reads the image.
    private BindGroup[] _upGroups = []; // One per level it fills, so none for the coarsest.
    private TextureView? _image;

    /// <param name="readable">Lets the levels be copied from, for tests.</param>
    public BlurChain(ResourceManager loader, BlurShaders shaders, string label, bool readable = false)
    {
        (_loader, _shaders, _label) = (loader, shaders, label);
        _levels = new LevelTexture(loader, label,
            TextureUsage.RenderAttachment | (readable ? TextureUsage.CopySrc : TextureUsage.None), MostLevels);
        var device = loader.Gpu.Device;
        _downLayout = shaders.Down.CreateBindGroupLayout0(device);
        _upLayout = shaders.Up.CreateBindGroupLayout0(device);
        using var downPipelineLayout = shaders.Down.CreatePipelineLayout(device, _downLayout);
        using var upPipelineLayout = shaders.Up.CreatePipelineLayout(device, _upLayout);
        using var downModule = shaders.Down.CreateShaderModule(device);
        using var upModule = shaders.Up.CreateShaderModule(device);
        var mix = new BlendComponent
        {
            SrcFactor = BlendFactor.Constant, DstFactor = BlendFactor.OneMinusConstant, Operation = BlendOperation.Add,
        };
        _downPipeline = CreatePipeline("down", downPipelineLayout, downModule, shaders.Down.VertexEntryPoint,
            shaders.Down.FragmentEntryPoint, null);
        _upPipeline = CreatePipeline("up", upPipelineLayout, upModule, shaders.Up.VertexEntryPoint,
            shaders.Up.FragmentEntryPoint, new BlendState { Color = mix, Alpha = mix });
        _firstUniforms = CreateUniforms("first");
        _laterUniforms = CreateUniforms("later");
        Sampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = $"{label} Sampler",
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
        }) ?? throw new InvalidOperationException("Dawn could not create the blur's sampler.");

        AjivaBuffer<BlurDownShader.DownUniforms> CreateUniforms(string step) =>
            loader.CreateBuffer<BlurDownShader.DownUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
                $"{label} Uniforms, {step}");

        RenderPipeline CreatePipeline(string step, PipelineLayout layout, ShaderModule module, string vertex,
            string fragment, BlendState? blend) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = $"{label}, {step}",
                Layout = layout,
                Vertex = new VertexState { Module = module, EntryPoint = vertex },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.CCW, CullMode = CullMode.Back,
                },
                Fragment = new FragmentState
                {
                    Module = module,
                    EntryPoint = fragment,
                    Targets =
                    [
                        new ColorTargetState
                            { Format = LevelTexture.Format, Blend = blend, WriteMask = ColorWriteMask.All },
                    ],
                },
            });
    }

    /// <summary>Filters within a level and repeats the border.</summary>
    public Sampler Sampler { get; }

    /// <summary>The texture whose level 0 is the result.</summary>
    public Texture Texture => _levels.Texture;

    /// <summary>
    /// Records the blur and returns its result at half the image's size, valid until the size changes. One chain can
    /// hold one blur per frame.
    /// </summary>
    /// <param name="pass">The name all its passes are timed under.</param>
    public TextureView Apply(CommandEncoder commands, Queue queue, TextureView image, u32 width, u32 height,
        BlurSettings settings, GpuTimer? timer, string pass)
    {
        EnsureGroups(image, width, height);
        Write(_firstUniforms, Math.Max(settings.Damping, 0), Math.Max(settings.Threshold, 0),
            Math.Clamp(settings.Knee, 0, 1));
        Write(_laterUniforms, 0, 0, 0);

        var clampedLevels = Math.Clamp(settings.Levels, 1f, _downGroups.Length);
        var count = Math.Clamp((i32)MathF.Ceiling(clampedLevels), 1, _downGroups.Length);
        var coarsestFraction = clampedLevels - (count - 1);
        for (var level = 0; level < count; level++)
        {
            using var down = BeginPass(level, LoadOp.Clear);
            down.SetPipeline(_downPipeline);
            down.SetBindGroup(0, _downGroups[level]);
            down.Draw(3, 1, 0, 0);
        }

        var spread = Math.Clamp(settings.Spread, 0, 1);
        for (var level = count - 2; level >= 0; level--)
        {
            var weight = level == count - 2 ? spread * coarsestFraction : spread;
            using var up = BeginPass(level, LoadOp.Load);
            up.SetPipeline(_upPipeline);
            up.SetBlendConstant(new Color(weight, weight, weight, weight));
            up.SetBindGroup(0, _upGroups[level]);
            up.Draw(3, 1, 0, 0);
        }

        return _levels.Levels[0];

        void Write(AjivaBuffer<BlurDownShader.DownUniforms> buffer, f32 damping, f32 threshold, f32 knee)
        {
            var uniforms = new BlurDownShader.DownUniforms { Damping = damping, Threshold = threshold, Knee = knee };
            queue.WriteBuffer(buffer.Buffer, buffer.OffsetBytes, new ReadOnlySpan<BlurDownShader.DownUniforms>(ref uniforms));
        }

        RenderPassEncoder BeginPass(i32 level, LoadOp load) => commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = _label,
            TimestampWrites = timer?.Pass(pass),
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = _levels.Levels[level], LoadOp = load, StoreOp = StoreOp.Store },
            ],
        });
    }

    private void EnsureGroups(TextureView image, u32 width, u32 height)
    {
        if (!_levels.EnsureSize(width, height) && ReferenceEquals(_image, image)) return;
        RetireGroups();
        _image = image;
        var device = _loader.Gpu.Device;
        var levels = _levels.Levels;
        _downGroups = new BindGroup[levels.Length];
        for (var i = 0; i < _downGroups.Length; i++)
        {
            var uniforms = i == 0 ? _firstUniforms : _laterUniforms;
            _downGroups[i] = _shaders.Down.CreateBindGroup0(device, _downLayout, uniforms.Buffer,
                i == 0 ? image : levels[i - 1], Sampler, ubOffset: uniforms.OffsetBytes, ubSize: uniforms.Size);
        }

        _upGroups = new BindGroup[levels.Length - 1];
        for (var i = 0; i < _upGroups.Length; i++)
            _upGroups[i] = _shaders.Up.CreateBindGroup0(device, _upLayout, levels[i + 1], Sampler);
    }

    private void RetireGroups()
    {
        foreach (var group in _downGroups) _loader.Retire(group);
        foreach (var group in _upGroups) _loader.Retire(group);
    }

    public bool IsUpToDate(BlurShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        RetireGroups();
        _levels.Dispose();
        _loader.Retire(_downPipeline);
        _loader.Retire(_upPipeline);
        _loader.Retire(_downLayout);
        _loader.Retire(_upLayout);
        _loader.Retire(Sampler);
        _firstUniforms.Dispose();
        _laterUniforms.Dispose();
    }
}
