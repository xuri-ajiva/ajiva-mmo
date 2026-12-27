using System.Numerics;
using Engine.Client.Renderer.Profiling;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.VirtualFramebuffers;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

internal readonly record struct ReflectionShaders(INearestDepthShader NearestDepth, IReflectionTraceShader Trace,
    IReflectionAccumulateShader Accumulate)
{
    public static ReflectionShaders From(IShaderManager shaders) => new(shaders.GetCurrentShader<INearestDepthShader>(),
        shaders.GetCurrentShader<IReflectionTraceShader>(), shaders.GetCurrentShader<IReflectionAccumulateShader>());
}

/// <summary>
/// What surfaces mirror of the screen, once depth, normals and roughness are known: one ray per smooth pixel
/// (<see cref="ReflectionTraceShader"/>), averaged over neighbours and frames (<see cref="ReflectionAccumulateShader"/>).
/// </summary>
/// <remarks>
/// The light comes from the previous frame's lit color, which is still in the G-buffer until this frame's is written over
/// it. It holds that frame's reflections, so mirrors in mirrors get one deeper every frame. The fog is not in it, so the
/// rays add their own.
/// </remarks>
internal sealed class ReflectionPipeline : IDisposable
{
    public const TextureFormat LightFormat = TextureFormat.RGBA16Float;
    public const TextureFormat RayDistanceFormat = TextureFormat.R16Float;
    public const TextureFormat FramesFormat = TextureFormat.RG16Float;

    private readonly ResourceManager _loader;
    private readonly GBuffer _gBuffer;
    private readonly ReflectionShaders _shaders;
    private readonly NearestDepthPyramid _nearestDepth;
    private readonly RenderPipeline _tracePipeline, _accumulatePipeline;
    private readonly BindGroupLayout _traceLayout, _accumulateLayout;
    private readonly AjivaBuffer<ReflectionTraceShader.TraceUniforms> _traceUniforms;
    private readonly AjivaBuffer<ReflectionAccumulateShader.AccumulateUniforms> _accumulateUniforms;
    private readonly Sampler _sampler;
    private readonly Texture _none;
    private readonly TextureView _noneView;

    private Texture? _light, _rayDistance;
    private TextureView? _lightView, _rayDistanceView;
    private (u32 Width, u32 Height) _size;

    // The averages of this and the last frame, which swap every frame. Each has the bind groups that write it.
    private readonly Averaged[] _averaged = [new(), new()];
    private i32 _current;
    private GroupKey? _groupKey;
    private u32 _frame;
    private Matrix4x4? _previousViewProjection;

    private readonly record struct GroupKey(TextureView Depth, TextureView Normal, TextureView Surface, TextureView PreviousColor,
        Buffer Fog, u64 FogOffset, u64 FogSize, Buffer SkyDiffuse);

    private sealed class Averaged
    {
        public Texture? Light, Frames;
        public TextureView? LightView, FramesView;
        public BindGroup? Trace, Accumulate;
    }

    public ReflectionPipeline(ResourceManager loader, ReflectionShaders shaders, GBuffer gBuffer)
    {
        (_loader, _shaders, _gBuffer) = (loader, shaders, gBuffer);
        _nearestDepth = new NearestDepthPyramid(loader, shaders.NearestDepth);
        var device = loader.Gpu.Device;
        _traceLayout = shaders.Trace.CreateBindGroupLayout0(device);
        _accumulateLayout = shaders.Accumulate.CreateBindGroupLayout0(device);
        using var traceLayout = shaders.Trace.CreatePipelineLayout(device, _traceLayout);
        using var accumulateLayout = shaders.Accumulate.CreatePipelineLayout(device, _accumulateLayout);
        using var traceModule = shaders.Trace.CreateShaderModule(device);
        using var accumulateModule = shaders.Accumulate.CreateShaderModule(device);
        _tracePipeline = CreateFullscreenPipeline("ReflectionTrace", traceLayout, traceModule, shaders.Trace.VertexEntryPoint,
            shaders.Trace.FragmentEntryPoint, LightFormat, RayDistanceFormat);
        _accumulatePipeline = CreateFullscreenPipeline("ReflectionAccumulate", accumulateLayout, accumulateModule,
            shaders.Accumulate.VertexEntryPoint, shaders.Accumulate.FragmentEntryPoint, LightFormat, FramesFormat);
        _traceUniforms = loader.CreateBuffer<ReflectionTraceShader.TraceUniforms>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Reflection Trace Uniforms");
        _accumulateUniforms = loader.CreateBuffer<ReflectionAccumulateShader.AccumulateUniforms>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Reflection Accumulate Uniforms");
        _sampler = device.CreateSampler(new SamplerDescriptor
        {
            Label = "Reflection Sampler",
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
        }) ?? throw new InvalidOperationException("Dawn could not create the reflections' sampler.");
        // WebGPU clears textures before their first use.
        _none = device.CreateTexture(Descriptor("No Reflections", 1, 1, LightFormat));
        _noneView = _none.CreateView();

        RenderPipeline CreateFullscreenPipeline(string label, PipelineLayout layout, ShaderModule module,
            string vertexEntryPoint, string fragmentEntryPoint, params TextureFormat[] targets) =>
            device.CreateRenderPipelineSync(new RenderPipelineDescriptor
            {
                Label = label,
                Layout = layout,
                Vertex = new VertexState { Module = module, EntryPoint = vertexEntryPoint },
                Primitive = new PrimitiveState
                {
                    Topology = PrimitiveTopology.TriangleList,
                    FrontFace = FrontFace.CCW,
                    CullMode = CullMode.Back,
                },
                Fragment = new FragmentState
                {
                    Module = module,
                    EntryPoint = fragmentEntryPoint,
                    Targets = [.. targets.Select(format => new ColorTargetState { Format = format, WriteMask = ColorWriteMask.All })],
                },
            });
    }

    /// <summary>A single texel without light, for what has no reflections of the screen.</summary>
    public TextureView None => _noneView;

    /// <summary>Forgets the last frames, for when the next one shows something else (a cut, another world).</summary>
    public void ResetHistory()
    {
        _previousViewProjection = null;
        _frame = 0;
    }

    /// <summary>
    /// Finds what surfaces mirror this frame: light in rgb, and in alpha how much of the mirrored light that is.
    /// <see cref="None"/> while <paramref name="settings"/> turns reflections off or the G-buffer has no size. Must run after
    /// the depth, normals and roughness of the G-buffer are drawn and before the lit color is.
    /// </summary>
    /// <param name="fog">Of the last frame.</param>
    public TextureView Apply(Queue queue, Reflections settings, Matrix4x4 view, Matrix4x4 projection, FogPipeline fog,
        SkyPipeline sky, GpuTimer? timer)
    {
        if (!settings.Enabled || !_gBuffer.TryGetForwardPassViews(out var previousColor, out var normal, out _, out var depth) ||
            !_gBuffer.TryGetSurfaceView(out var surface))
        {
            ReleaseTargets();
            return _noneView;
        }

        var (width, height) = (previousColor.Tex.GetWidth(), previousColor.Tex.GetHeight());
        EnsureTargets(width, height);
        if (!Matrix4x4.Invert(projection, out var inverseProjection) || !Matrix4x4.Invert(view, out var inverseView))
            throw new InvalidOperationException("The camera's view or projection matrix can't be inverted.");

        var viewProjection = view * projection;
        var hasHistory = _previousViewProjection is not null;
        // System.Numerics multiplies row vectors, so this reads left to right: to world, then last frame's clip.
        var viewToPreviousClip = inverseView * (_previousViewProjection ?? viewProjection);
        _previousViewProjection = viewProjection;
        // Wraps before the shader's 32-bit floats get too coarse for its fraction.
        _frame = (_frame + 1) % 1024;

        var trace = new ReflectionTraceShader.TraceUniforms
        {
            ViewRef = view,
            InverseViewRef = inverseView,
            ProjectionRef = projection,
            InverseProjectionRef = inverseProjection,
            ViewToPreviousClipRef = viewToPreviousClip,
            ViewportSize = new vec2(width, height),
            DepthScale = projection.M43,
            DepthOffset = projection.M33,
            // The last frame's light is all there is to mirror.
            MaxRoughness = hasHistory ? settings.MaxRoughness : 0,
            Thickness = settings.Thickness,
            MaxSteps = settings.MaxSteps,
            Frame = _frame,
            Levels = 0,
        };
        var key = new GroupKey(depth.DepthOnlyView, normal.View, surface.View, previousColor.View, fog.Uniforms.Buffer,
            fog.Uniforms.OffsetBytes, fog.Uniforms.Size, sky.Diffuse);
        if (_groupKey != key)
        {
            ReleaseBindGroups();
            _groupKey = key;
        }

        _nearestDepth.EnsureSize(depth.DepthOnlyView, width, height);
        trace.Levels = _nearestDepth.LevelCount;
        queue.WriteBuffer(_traceUniforms.Buffer, _traceUniforms.OffsetBytes,
            new ReadOnlySpan<ReflectionTraceShader.TraceUniforms>(ref trace));
        var accumulate = new ReflectionAccumulateShader.AccumulateUniforms
        {
            InverseProjectionRef = inverseProjection,
            ViewToPreviousClipRef = viewToPreviousClip,
            ViewportSize = new vec2(width, height),
            DepthScale = projection.M43,
            DepthOffset = projection.M33,
            HasHistory = hasHistory ? 1u : 0u,
            MaxFrames = Math.Max(settings.Frames, 1),
            MaxRoughness = settings.MaxRoughness,
            Frame = _frame,
        };
        queue.WriteBuffer(_accumulateUniforms.Buffer, _accumulateUniforms.OffsetBytes,
            new ReadOnlySpan<ReflectionAccumulateShader.AccumulateUniforms>(ref accumulate));

        _current = 1 - _current;
        var (averaged, history) = (_averaged[_current], _averaged[1 - _current]);
        var device = _loader.Gpu.Device;
        averaged.Trace ??= _shaders.Trace.CreateBindGroup0(device, _traceLayout, _traceUniforms.Buffer, key.Fog, key.SkyDiffuse,
            key.Depth, _nearestDepth.View, key.Normal, key.Surface, key.PreviousColor, _sampler, history.FramesView!,
            ubOffset: _traceUniforms.OffsetBytes, ubSize: _traceUniforms.Size,
            ubFogOffset: key.FogOffset, ubFogSize: key.FogSize);
        averaged.Accumulate ??= _shaders.Accumulate.CreateBindGroup0(device, _accumulateLayout, _accumulateUniforms.Buffer,
            _lightView!, _rayDistanceView!, history.LightView!, history.FramesView!, key.Depth, key.Normal, key.Surface,
            ubOffset: _accumulateUniforms.OffsetBytes, ubSize: _accumulateUniforms.Size);

        using var commands = device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "Reflections" });
        _nearestDepth.Build(commands, timer?.Pass(RenderPassNames.Reflections));
        Draw(commands, "ReflectionTrace", _tracePipeline, averaged.Trace, _lightView!, _rayDistanceView!, timer);
        Draw(commands, "ReflectionAccumulate", _accumulatePipeline, averaged.Accumulate, averaged.LightView!, averaged.FramesView!, timer);
        commands.FinishAndSubmit(queue);
        return averaged.LightView!;
    }

    private static void Draw(CommandEncoder commands, string label, RenderPipeline pipeline, BindGroup group, TextureView first,
        TextureView second, GpuTimer? timer)
    {
        using var pass = commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = label,
            TimestampWrites = timer?.Pass(RenderPassNames.Reflections),
            ColorAttachments =
            [
                new RenderPassColorAttachment { View = first, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
                new RenderPassColorAttachment { View = second, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store },
            ],
        });
        pass.SetPipeline(pipeline);
        pass.SetBindGroup(0, group);
        pass.Draw(3, 1, 0, 0);
    }

    private static TextureDescriptor Descriptor(string label, u32 width, u32 height, TextureFormat format) => new()
    {
        Label = label,
        Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
        Dimension = TextureDimension.D2,
        Size = new Extent3D(width, height, 1),
        Format = format,
        MipLevelCount = 1,
        SampleCount = 1,
    };

    private void EnsureTargets(u32 width, u32 height)
    {
        if (_lightView is not null && _size == (width, height)) return;
        ReleaseTargets();
        var device = _loader.Gpu.Device;
        _light = device.CreateTexture(Descriptor("Reflection Rays", width, height, LightFormat));
        _rayDistance = device.CreateTexture(Descriptor("Reflection Ray Distances", width, height, RayDistanceFormat));
        _lightView = _light.CreateView();
        _rayDistanceView = _rayDistance.CreateView();
        foreach (var averaged in _averaged)
        {
            averaged.Light = device.CreateTexture(Descriptor("Reflections", width, height, LightFormat));
            averaged.Frames = device.CreateTexture(Descriptor("Reflection Frames", width, height, FramesFormat));
            averaged.LightView = averaged.Light.CreateView();
            averaged.FramesView = averaged.Frames.CreateView();
        }

        _size = (width, height);
    }

    private void ReleaseTargets()
    {
        ResetHistory();
        if (_lightView is null) return;
        ReleaseBindGroups();
        foreach (var averaged in _averaged)
        {
            _loader.Retire(averaged.LightView!);
            _loader.Retire(averaged.FramesView!);
            _loader.Retire(averaged.Light!);
            _loader.Retire(averaged.Frames!);
            (averaged.Light, averaged.LightView, averaged.Frames, averaged.FramesView) = (null, null, null, null);
        }

        _loader.Retire(_lightView);
        _loader.Retire(_rayDistanceView!);
        _loader.Retire(_light!);
        _loader.Retire(_rayDistance!);
        (_light, _lightView, _rayDistance, _rayDistanceView) = (null, null, null, null);
    }

    private void ReleaseBindGroups()
    {
        foreach (var averaged in _averaged)
        {
            if (averaged.Trace is not null) _loader.Retire(averaged.Trace);
            if (averaged.Accumulate is not null) _loader.Retire(averaged.Accumulate);
            (averaged.Trace, averaged.Accumulate) = (null, null);
        }

        _groupKey = null;
    }

    public bool IsUpToDate(ReflectionShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        ReleaseTargets();
        _nearestDepth.Dispose();
        _loader.Retire(_tracePipeline);
        _loader.Retire(_accumulatePipeline);
        _loader.Retire(_traceLayout);
        _loader.Retire(_accumulateLayout);
        _loader.Retire(_sampler);
        _loader.Retire(_noneView);
        _loader.Retire(_none);
        _traceUniforms.Dispose();
        _accumulateUniforms.Dispose();
    }
}
