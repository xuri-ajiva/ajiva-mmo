using System.Numerics;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.VirtualFramebuffers;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;
using Engine.Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>The shaders of <see cref="DefocusPipeline"/>; equal while none was reloaded.</summary>
internal readonly record struct DefocusShaders(IDefocusFocusShader Focus, IDefocusPrepareShader Prepare,
    IColorDownsampleShader Downsample, IDefocusSplitShader Split, IDefocusReachShader Reach, IDefocusGatherShader Gather,
    IDefocusLampShader Lamp, IDefocusMergeShader Merge)
{
    public static DefocusShaders From(IShaderManager shaders) => new(shaders.GetCurrentShader<IDefocusFocusShader>(),
        shaders.GetCurrentShader<IDefocusPrepareShader>(), shaders.GetCurrentShader<IColorDownsampleShader>(),
        shaders.GetCurrentShader<IDefocusSplitShader>(), shaders.GetCurrentShader<IDefocusReachShader>(),
        shaders.GetCurrentShader<IDefocusGatherShader>(), shaders.GetCurrentShader<IDefocusLampShader>(),
        shaders.GetCurrentShader<IDefocusMergeShader>());
}

/// <summary>
/// Blurs what is out of focus (<see cref="DepthOfField"/>), in the exposed picture before bloom. In half size it splits the
/// picture at the focus (<see cref="DefocusSplitShader"/>), spreads both parts out (<see cref="DefocusGatherShader"/>), draws
/// a disc for each small bright thing (<see cref="DefocusLampShader"/>), and puts all of it together in full size
/// (<see cref="DefocusMergeShader"/>).
/// </summary>
[ExcludeFromInterception] // No per-call instrumentation in the frame's inner steps.
internal sealed class DefocusPipeline : IDisposable
{
    /// <summary>Lamps that get a disc of their own; what is more is blurred with everything else.</summary>
    internal const u32 MostLamps = 8192;

    /// <summary>Discs as wide as the tiles that <see cref="DefocusReachShader"/> looks at around a tile.</summary>
    private const f32 WidestRadius = 40;

    private const TextureFormat Format = TextureFormat.RGBA16Float;
    private const u32 GroupSize = 8, TileSize = 8;
    private const u64 LampSize = 32;

    private static readonly u32[] NoLamps = [6, 0, 0, 0];

    private readonly ResourceManager _loader;
    private readonly DefocusShaders _shaders;
    private readonly BindGroupLayout _focusLayout, _prepareLayout, _splitLayout, _reachLayout, _gatherLayout, _lampLayout, _mergeLayout;
    private readonly ComputePipeline _focusPipeline, _preparePipeline, _splitPipeline, _reachPipeline, _gatherPipeline;
    private readonly RenderPipeline _lampPipeline, _mergePipeline;
    private readonly AjivaBuffer<DefocusUniforms> _uniforms;
    private readonly Buffer _focus, _lamps, _lampArguments;
    private readonly ColorPyramid _halfPyramid, _behindPyramid, _beforePyramid;
    private readonly RenderTexture _result;

    private Targets? _targets;
    private Groups? _groups;
    private (TextureView Scene, TextureView Depth)? _groupKey;

    public DefocusPipeline(ResourceManager loader, DefocusShaders shaders)
    {
        (_loader, _shaders) = (loader, shaders);
        var device = loader.Gpu.Device;
        _focusLayout = shaders.Focus.CreateBindGroupLayout0(device);
        _prepareLayout = shaders.Prepare.CreateBindGroupLayout0(device);
        _splitLayout = shaders.Split.CreateBindGroupLayout0(device);
        _reachLayout = shaders.Reach.CreateBindGroupLayout0(device);
        _gatherLayout = shaders.Gather.CreateBindGroupLayout0(device);
        _lampLayout = shaders.Lamp.CreateBindGroupLayout0(device);
        _mergeLayout = shaders.Merge.CreateBindGroupLayout0(device);
        _focusPipeline = Compute("Focus", shaders.Focus.CreatePipelineLayout(device, _focusLayout), shaders.Focus.CreateShaderModule(device), shaders.Focus.ComputeEntryPoint);
        _preparePipeline = Compute("Defocus Prepare", shaders.Prepare.CreatePipelineLayout(device, _prepareLayout), shaders.Prepare.CreateShaderModule(device), shaders.Prepare.ComputeEntryPoint);
        _splitPipeline = Compute("Defocus Split", shaders.Split.CreatePipelineLayout(device, _splitLayout), shaders.Split.CreateShaderModule(device), shaders.Split.ComputeEntryPoint);
        _reachPipeline = Compute("Defocus Reach", shaders.Reach.CreatePipelineLayout(device, _reachLayout), shaders.Reach.CreateShaderModule(device), shaders.Reach.ComputeEntryPoint);
        _gatherPipeline = Compute("Defocus Gather", shaders.Gather.CreatePipelineLayout(device, _gatherLayout), shaders.Gather.CreateShaderModule(device), shaders.Gather.ComputeEntryPoint);
        _lampPipeline = Render("Defocused Lamps", shaders.Lamp.CreatePipelineLayout(device, _lampLayout), shaders.Lamp.CreateShaderModule(device),
            shaders.Lamp.VertexEntryPoint, shaders.Lamp.FragmentEntryPoint, new BlendState
            {
                Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One },
                Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One },
            });
        _mergePipeline = Render("Defocus Merge", shaders.Merge.CreatePipelineLayout(device, _mergeLayout), shaders.Merge.CreateShaderModule(device),
            shaders.Merge.VertexEntryPoint, shaders.Merge.FragmentEntryPoint, null);

        _uniforms = loader.CreateBuffer<DefocusUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Defocus Uniforms");
        _focus = CreateBuffer("Focus", BufferUsage.Storage | BufferUsage.Uniform | BufferUsage.CopyDst, 16);
        _lamps = CreateBuffer("Defocused Lamps", BufferUsage.Storage, MostLamps * LampSize);
        _lampArguments = CreateBuffer("Defocused Lamp Arguments",
            BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDst | BufferUsage.CopySrc, sizeof(u32) * 4);
        _halfPyramid = new ColorPyramid(loader, shaders.Downsample, "Defocus Pyramid");
        _behindPyramid = new ColorPyramid(loader, shaders.Downsample, "Defocus Behind Pyramid");
        _beforePyramid = new ColorPyramid(loader, shaders.Downsample, "Defocus Before Pyramid");
        _result = RenderTexture.Create(loader, Format, label: "Picture with Depth of Field");
        ResetHistory();

        Buffer CreateBuffer(string label, BufferUsage usage, u64 size) =>
            device.CreateBuffer(new BufferDescriptor { Label = label, Usage = usage, Size = size });

        ComputePipeline Compute(string label, PipelineLayout layout, ShaderModule module, string entryPoint)
        {
            using (layout)
            using (module)
                return device.CreateComputePipelineSync(new ComputePipelineDescriptor
                {
                    Label = label, Layout = layout, Compute = new ComputeState { Module = module, EntryPoint = entryPoint },
                });
        }

        RenderPipeline Render(string label, PipelineLayout layout, ShaderModule module, string vertex, string fragment, BlendState? blend)
        {
            using (layout)
            using (module)
                return device.CreateRenderPipelineSync(new RenderPipelineDescriptor
                {
                    Label = label,
                    Layout = layout,
                    Vertex = new VertexState { Module = module, EntryPoint = vertex },
                    Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.CCW, CullMode = CullMode.None },
                    Fragment = new FragmentState
                    {
                        Module = module,
                        EntryPoint = fragment,
                        Targets = [new ColorTargetState { Format = Format, Blend = blend, WriteMask = ColorWriteMask.All }],
                    },
                });
        }
    }

    /// <summary>How many lamps the last frame drew, and more if they were too many, to copy from.</summary>
    internal Buffer LampArguments => _lampArguments;

    /// <summary>The picture of the last frame, to copy from.</summary>
    internal Texture Texture => _result.TryGetTargets(out var result) ? result.Tex : throw new InvalidOperationException("There is no picture yet.");

    /// <summary>Focuses at once in the next frame, for when it shows something else.</summary>
    public void ResetHistory()
    {
        var unknown = new FocusState { Nearness = -1 };
        _loader.Gpu.Queue.WriteBuffer(_focus, 0, new ReadOnlySpan<FocusState>(ref unknown));
    }

    /// <summary>Records the passes and returns the picture, which is a new one.</summary>
    /// <param name="scene">In linear light with the exposure applied.</param>
    /// <param name="depth">The scene's, one per pixel.</param>
    public TextureView Apply(CommandEncoder commands, Queue queue, DepthOfField settings, Matrix4x4 projection, TextureView scene,
        TextureView depth, u32 width, u32 height, f32 deltaTime, GpuTimer? timer)
    {
        var targets = EnsureTargets(width, height);
        _result.EnsureSize(width, height);
        if (!_result.TryGetTargets(out var result)) throw new InvalidOperationException("The picture with depth of field has no texture.");

        queue.WriteBuffer(_uniforms.Buffer, _uniforms.OffsetBytes, [UniformsOf(settings, projection, width, height, deltaTime)]);
        queue.WriteBuffer(_lampArguments, 0, NoLamps);
        // Before the bind groups, which hold the pyramids' textures.
        _halfPyramid.EnsureSize(targets.Width, targets.Height);
        _behindPyramid.EnsureSize(targets.Width, targets.Height);
        _beforePyramid.EnsureSize(targets.Width, targets.Height);
        var groups = EnsureGroups(targets, scene, depth);

        using (var pass = Begin("Defocus Prepare"))
        {
            pass.SetPipeline(_focusPipeline);
            pass.SetBindGroup(0, groups.Focus);
            pass.DispatchWorkgroups(1, 1, 1);
            Dispatch(pass, _preparePipeline, groups.Prepare, targets.Width, targets.Height);
        }

        _halfPyramid.Build(commands, targets.Half, targets.Width, targets.Height, timer?.Pass(RenderPassNames.DepthOfField));
        using (var pass = Begin("Defocus Split"))
        {
            // Every thread takes four pixels.
            Dispatch(pass, _splitPipeline, groups.Split, (targets.Width + 1) / 2, (targets.Height + 1) / 2);
            Dispatch(pass, _reachPipeline, groups.Widest, targets.TilesAcross, targets.TilesDown);
            Dispatch(pass, _reachPipeline, groups.Reach, targets.TilesAcross, targets.TilesDown);
        }

        _behindPyramid.Build(commands, targets.Behind, targets.Width, targets.Height, timer?.Pass(RenderPassNames.DepthOfField));
        _beforePyramid.Build(commands, targets.Before, targets.Width, targets.Height, timer?.Pass(RenderPassNames.DepthOfField));
        using (var pass = Begin("Defocus Gather")) Dispatch(pass, _gatherPipeline, groups.Gather, targets.Width, targets.Height);

        using (var pass = Draw("Defocused Lamps", targets.Lamps, _lampPipeline, groups.Lamp)) pass.DrawIndirect(_lampArguments, 0);
        using (var pass = Draw("Defocus Merge", result.View, _mergePipeline, groups.Merge)) pass.Draw(3, 1, 0, 0);
        return result.View;

        ComputePassEncoder Begin(string label) => commands.BeginComputePass(new ComputePassDescriptor
            { Label = label, TimestampWrites = timer?.Pass(RenderPassNames.DepthOfField) });

        RenderPassEncoder Draw(string label, TextureView target, RenderPipeline pipeline, BindGroup group)
        {
            var pass = commands.BeginRenderPass(new RenderPassDescriptor
            {
                Label = label,
                TimestampWrites = timer?.Pass(RenderPassNames.DepthOfField),
                ColorAttachments = [new RenderPassColorAttachment { View = target, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store }],
            });
            pass.SetPipeline(pipeline);
            pass.SetBindGroup(0, group);
            return pass;
        }

        static void Dispatch(ComputePassEncoder pass, ComputePipeline pipeline, BindGroup group, u32 across, u32 down)
        {
            pass.SetPipeline(pipeline);
            pass.SetBindGroup(0, group);
            pass.DispatchWorkgroups((across + GroupSize - 1) / GroupSize, (down + GroupSize - 1) / GroupSize, 1);
        }
    }

    internal static DefocusUniforms UniformsOf(DepthOfField settings, Matrix4x4 projection, u32 width, u32 height, f32 deltaTime) => new()
    {
        Size = new vec2((width + 1) / 2, (height + 1) / 2),
        DepthScale = projection.M43,
        DepthOffset = projection.M33,
        // From the width of a disc in heights of the picture to its radius in pixels of half the size.
        DiscScale = settings.Aperture * height / 4,
        MostRadius = Math.Clamp(settings.MostBlur * height / 4, 0, WidestRadius),
        FocusDistance = Math.Max(settings.FocusDistance, 0),
        FocusShare = settings.FocusSeconds <= 0 || deltaTime <= 0 ? 1 : 1 - MathF.Exp(-deltaTime / settings.FocusSeconds),
        Blur = (u32)settings.Blur,
        MostLamps = MostLamps,
    };

    private Targets EnsureTargets(u32 width, u32 height)
    {
        var (across, down) = ((width + 1) / 2, (height + 1) / 2);
        if (_targets is { } current && (current.Width, current.Height) == (across, down)) return current;
        ReleaseGroups();
        _targets?.Release(_loader);
        return _targets = new Targets(_loader.Gpu.Device, across, down);
    }

    private Groups EnsureGroups(Targets targets, TextureView scene, TextureView depth)
    {
        if (_groups is { } current && _groupKey == (scene, depth)) return current;
        ReleaseGroups();
        _groupKey = (scene, depth);
        var device = _loader.Gpu.Device;
        var (uniforms, offset, size) = (_uniforms.Buffer, _uniforms.OffsetBytes, _uniforms.Size);
        var sampler = _halfPyramid.Sampler;
        return _groups = new Groups(
            Focus: _shaders.Focus.CreateBindGroup0(device, _focusLayout, uniforms, depth, _focus, ubOffset: offset, ubSize: size),
            Prepare: _shaders.Prepare.CreateBindGroup0(device, _prepareLayout, uniforms, _focus, scene, depth, targets.Half,
                ubOffset: offset, ubSize: size),
            Split: _shaders.Split.CreateBindGroup0(device, _splitLayout, uniforms, targets.Half, _halfPyramid.View, sampler,
                targets.Behind, targets.Before, _lamps, _lampArguments, ubOffset: offset, ubSize: size),
            Widest: _shaders.Reach.CreateBindGroup0(device, _reachLayout, targets.Half, targets.Widest),
            Reach: _shaders.Reach.CreateBindGroup0(device, _reachLayout, targets.Widest, targets.Reach),
            Gather: _shaders.Gather.CreateBindGroup0(device, _gatherLayout, uniforms, targets.Half, _halfPyramid.View, targets.Reach, targets.Behind,
                _behindPyramid.View, targets.Before, _beforePyramid.View, sampler, targets.BlurredBehind, targets.BlurredBefore,
                ubOffset: offset, ubSize: size),
            Lamp: _shaders.Lamp.CreateBindGroup0(device, _lampLayout, uniforms, _lamps, targets.Half, ubOffset: offset, ubSize: size),
            Merge: _shaders.Merge.CreateBindGroup0(device, _mergeLayout, uniforms, _focus, scene, depth, targets.BlurredBehind,
                targets.BlurredBefore, targets.Lamps, sampler, ubOffset: offset, ubSize: size));
    }

    private void ReleaseGroups()
    {
        _groups?.Release(_loader);
        (_groups, _groupKey) = (null, null);
    }

    public bool IsUpToDate(DefocusShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        ReleaseGroups();
        _targets?.Release(_loader);
        _targets = null;
        _halfPyramid.Dispose();
        _behindPyramid.Dispose();
        _beforePyramid.Dispose();
        _result.Release();
        foreach (var pipeline in (ReadOnlySpan<ComputePipeline>)[_focusPipeline, _preparePipeline, _splitPipeline, _reachPipeline, _gatherPipeline])
            _loader.Retire(pipeline);
        _loader.Retire(_lampPipeline);
        _loader.Retire(_mergePipeline);
        foreach (var layout in (ReadOnlySpan<BindGroupLayout>)[_focusLayout, _prepareLayout, _splitLayout, _reachLayout, _gatherLayout, _lampLayout, _mergeLayout])
            _loader.Retire(layout);
        _loader.Retire(_focus);
        _loader.Retire(_lamps);
        _loader.Retire(_lampArguments);
        _uniforms.Dispose();
    }

    private sealed record Groups(BindGroup Focus, BindGroup Prepare, BindGroup Split, BindGroup Widest, BindGroup Reach,
        BindGroup Gather, BindGroup Lamp, BindGroup Merge)
    {
        public void Release(ResourceManager loader)
        {
            foreach (var group in (ReadOnlySpan<BindGroup>)[Focus, Prepare, Split, Widest, Reach, Gather, Lamp, Merge]) loader.Retire(group);
        }
    }

    /// <summary>What lies between the passes, for pictures of one size.</summary>
    private sealed class Targets
    {
        private readonly List<Texture> _textures = [];
        private readonly List<TextureView> _views = [];

        public Targets(Device device, u32 width, u32 height)
        {
            (Width, Height) = (width, height);
            (TilesAcross, TilesDown) = ((width + TileSize - 1) / TileSize, (height + TileSize - 1) / TileSize);
            Half = Create("Half", width, height);
            Behind = Create("Behind", width, height);
            Before = Create("Before", width, height);
            BlurredBehind = Create("Blurred Behind", width, height);
            BlurredBefore = Create("Blurred Before", width, height);
            Lamps = Create("Lamps", width, height, TextureUsage.RenderAttachment);
            Widest = Create("Widest", TilesAcross, TilesDown);
            Reach = Create("Reach", TilesAcross, TilesDown);

            TextureView Create(string label, u32 across, u32 down, TextureUsage usage = TextureUsage.StorageBinding)
            {
                var texture = device.CreateTexture(new TextureDescriptor
                {
                    Label = $"Defocus {label}",
                    Usage = usage | TextureUsage.TextureBinding,
                    Dimension = TextureDimension.D2,
                    Size = new Extent3D(across, down, 1),
                    Format = Format,
                    MipLevelCount = 1,
                    SampleCount = 1,
                });
                _textures.Add(texture);
                _views.Add(texture.CreateView());
                return _views[^1];
            }
        }

        public u32 Width { get; }
        public u32 Height { get; }
        public u32 TilesAcross { get; }
        public u32 TilesDown { get; }
        public TextureView Half { get; }
        public TextureView Behind { get; }
        public TextureView Before { get; }
        public TextureView BlurredBehind { get; }
        public TextureView BlurredBefore { get; }
        public TextureView Lamps { get; }
        public TextureView Widest { get; }
        public TextureView Reach { get; }

        public void Release(ResourceManager loader)
        {
            foreach (var view in _views) loader.Retire(view);
            foreach (var texture in _textures) loader.Retire(texture);
        }
    }
}
