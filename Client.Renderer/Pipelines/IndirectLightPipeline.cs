using System.Numerics;
using Client.Renderer.Profiling;
using Client.Renderer.Resources;
using Client.Renderer.VirtualFramebuffers;
using Client.WebGpu;
using Client.Wgsl;
using GlmSharp;
using WebGpuSharp;

namespace Client.Renderer.Pipelines;

/// <summary>
/// Screen-space ambient occlusion and indirect light between the Forward+ prepass and the lit pass: a visibility
/// bitmask pass at half resolution (<see cref="VisibilityBitmaskShader"/>) over the prepass depth and normals, then a
/// denoise that brings it back to full resolution (<see cref="IndirectDenoiseShader"/>). Indirect light comes from the
/// previous frame's lit color, which is still in the G-buffer's lit-color target until the lit pass resolves over it.
/// </summary>
/// <remarks>
/// The result holds indirect light in rgb and sky visibility in alpha, at the G-buffer's size. Because each frame's
/// indirect light reads the frame before, light bounces once more every frame.
/// </remarks>
public sealed class IndirectLightPipeline : IDisposable
{
    public const TextureFormat ResultFormat = TextureFormat.RGBA16Float;

    private readonly ResourceManager _loader;
    private readonly GBuffer _gBuffer;
    private readonly IVisibilityBitmaskShader _bitmaskShader;
    private readonly IIndirectDenoiseShader _denoiseShader;
    private readonly ColorPyramid _previousColors;

    private readonly RenderPipeline _bitmaskPipeline;
    private readonly RenderPipeline _denoisePipeline;
    private readonly BindGroupLayout _bitmaskLayout;
    private readonly BindGroupLayout _denoiseLayout;
    private readonly AjivaBuffer<VisibilityBitmaskShader.BitmaskUniforms> _bitmaskUniforms;
    private readonly AjivaBuffer<IndirectDenoiseShader.DenoiseUniforms> _denoiseUniforms;

    private BindGroup? _bitmaskBindGroup;
    private (TextureView Depth, TextureView Normal, TextureView PrevColor, Sampler PrevSampler, TextureView PrevDepth)? _bitmaskKey;
    private BindGroup? _denoiseBindGroup;
    private (TextureView Noisy, TextureView Depth, TextureView Normal)? _denoiseKey;
    private Texture? _noisy;
    private TextureView? _noisyView;
    private Texture? _result;
    private TextureView? _resultView;
    private Texture? _previousDepth;
    private TextureView? _previousDepthView;
    private (u32 Width, u32 Height) _size;

    // Last frame's view * projection and reversed-Z depth conversion parameters, for reprojecting samples.
    private Matrix4x4? _previousViewProjection;
    private (f32 Scale, f32 Offset) _previousDepthParams;
    private bool _hasPreviousDepth;

    public IndirectLightPipeline(ResourceManager loader, IVisibilityBitmaskShader bitmaskShader,
        IIndirectDenoiseShader denoiseShader, IColorDownsampleShader downsampleShader, GBuffer gBuffer)
    {
        _loader = loader;
        _gBuffer = gBuffer;
        _bitmaskShader = bitmaskShader;
        _denoiseShader = denoiseShader;
        _previousColors = new ColorPyramid(loader, downsampleShader, "Indirect Light Source");
        var device = loader.Gpu.Device;

        _bitmaskLayout = bitmaskShader.CreateBindGroupLayout0(device);
        _denoiseLayout = denoiseShader.CreateBindGroupLayout0(device);
        using var bitmaskPipelineLayout = bitmaskShader.CreatePipelineLayout(device, _bitmaskLayout);
        using var denoisePipelineLayout = denoiseShader.CreatePipelineLayout(device, _denoiseLayout);
        using var bitmaskModule = bitmaskShader.CreateShaderModule(device);
        using var denoiseModule = denoiseShader.CreateShaderModule(device);

        _bitmaskPipeline = CreateFullscreenPipeline("VisibilityBitmask", bitmaskPipelineLayout, bitmaskModule,
            bitmaskShader.VertexEntryPoint, bitmaskShader.FragmentEntryPoint);
        _denoisePipeline = CreateFullscreenPipeline("IndirectDenoise", denoisePipelineLayout, denoiseModule,
            denoiseShader.VertexEntryPoint, denoiseShader.FragmentEntryPoint);

        _bitmaskUniforms = loader.CreateBuffer<VisibilityBitmaskShader.BitmaskUniforms>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Visibility Bitmask Uniforms");
        _denoiseUniforms = loader.CreateBuffer<IndirectDenoiseShader.DenoiseUniforms>(
            BufferUsage.Uniform | BufferUsage.CopyDst, 1, "Indirect Denoise Uniforms");

        RenderPipeline CreateFullscreenPipeline(string label, PipelineLayout layout, ShaderModule module,
            string vertexEntryPoint, string fragmentEntryPoint) =>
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
                    Targets = [new ColorTargetState { Format = ResultFormat, WriteMask = ColorWriteMask.All }],
                },
            });
    }

    /// <summary>
    /// Computes this frame's indirect light and visibility, or, when <paramref name="settings"/> turns it off, fills
    /// the result with full visibility and no light. Must run after the prepass and before the lit pass.
    /// Returns false while the G-buffer has no size.
    /// </summary>
    public bool TryApply(Queue queue, IndirectLighting settings, Matrix4x4 view, Matrix4x4 projection,
        GpuTimer? timer, out TextureView result)
    {
        if (!_gBuffer.TryGetForwardPassViews(out var previousColor, out var normal, out _, out var depth))
        {
            result = null!;
            return false;
        }

        var width = previousColor.Tex.GetWidth();
        var height = previousColor.Tex.GetHeight();
        EnsureTargets(width, height);
        result = _resultView!;

        var viewProjection = view * projection;
        var previousViewProjection = _previousViewProjection ?? viewProjection;
        _previousViewProjection = viewProjection;

        using var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
            { Label = "IndirectLight" });
        if (!settings.Enabled)
        {
            _hasPreviousDepth = false;
            _previousViewProjection = null;
            // An empty pass that only clears: alpha 1 is full visibility.
            using (BeginPass(commands, "IndirectLight_Off", _resultView!, new Color(0, 0, 0, 1),
                       timer?.Pass(RenderPassNames.IndirectLightOff))) { }
            commands.FinishAndSubmit(queue);
            return true;
        }

        if (!Matrix4x4.Invert(projection, out var inverseProjection) || !Matrix4x4.Invert(view, out var inverseView))
        {
            throw new InvalidOperationException("The camera's view or projection matrix can't be inverted.");
        }

        var bitmask = new VisibilityBitmaskShader.BitmaskUniforms
        {
            ViewRef = view,
            InverseProjectionRef = inverseProjection,
            // System.Numerics multiplies row vectors, so this reads left to right: to world, then last frame's clip.
            ViewToPreviousClipRef = inverseView * previousViewProjection,
            ViewportSize = new vec2(width, height),
            Radius = settings.Radius,
            Thickness = settings.Thickness,
            ProjectionScale = MathF.Abs(projection.M22) * height * 0.5f,
            // Keeps the samples of pixels close to the camera from spreading over the whole screen.
            MaxRadiusPixels = height * 0.25f,
            SliceCount = Math.Max(settings.SliceCount, 1),
            StepCount = Math.Max(settings.StepCount, 1),
            PreviousDepthScale = _previousDepthParams.Scale,
            PreviousDepthOffset = _previousDepthParams.Offset,
            HasPreviousDepth = _hasPreviousDepth ? 1u : 0u,
        };
        queue.WriteBuffer(_bitmaskUniforms.Buffer, _bitmaskUniforms.OffsetBytes,
            new ReadOnlySpan<VisibilityBitmaskShader.BitmaskUniforms>(ref bitmask));
        var denoise = new IndirectDenoiseShader.DenoiseUniforms
        {
            InverseProjectionRef = inverseProjection,
            AoStrength = Math.Max(settings.AoStrength, 0f),
            IndirectStrength = Math.Max(settings.IndirectStrength, 0f),
        };
        queue.WriteBuffer(_denoiseUniforms.Buffer, _denoiseUniforms.OffsetBytes,
            new ReadOnlySpan<IndirectDenoiseShader.DenoiseUniforms>(ref denoise));

        _previousColors.Build(commands, previousColor.View, width, height, timer?.Pass(RenderPassNames.IndirectLight));

        var device = _loader.Gpu.Device;
        var bitmaskKey = (depth.DepthOnlyView, normal.View, _previousColors.View, _previousColors.Sampler, _previousDepthView!);
        if (_bitmaskBindGroup is null || _bitmaskKey != bitmaskKey)
        {
            if (_bitmaskBindGroup is not null) _loader.Retire(_bitmaskBindGroup);
            _bitmaskBindGroup = _bitmaskShader.CreateBindGroup0(device, _bitmaskLayout, _bitmaskUniforms.Buffer,
                depth.DepthOnlyView, normal.View, _previousColors.View, _previousColors.Sampler, _previousDepthView!,
                ubOffset: _bitmaskUniforms.OffsetBytes, ubSize: _bitmaskUniforms.Size);
            _bitmaskKey = bitmaskKey;
        }

        var denoiseKey = (_noisyView!, depth.DepthOnlyView, normal.View);
        if (_denoiseBindGroup is null || _denoiseKey != denoiseKey)
        {
            if (_denoiseBindGroup is not null) _loader.Retire(_denoiseBindGroup);
            _denoiseBindGroup = _denoiseShader.CreateBindGroup0(device, _denoiseLayout, _denoiseUniforms.Buffer,
                _noisyView!, depth.DepthOnlyView, normal.View, ubOffset: _denoiseUniforms.OffsetBytes,
                ubSize: _denoiseUniforms.Size);
            _denoiseKey = denoiseKey;
        }

        using (var pass = BeginPass(commands, "VisibilityBitmask", _noisyView!, new Color(0, 0, 0, 1),
                   timer?.Pass(RenderPassNames.IndirectLight)))
        {
            pass.SetPipeline(_bitmaskPipeline);
            pass.SetBindGroup(0, _bitmaskBindGroup);
            pass.Draw(3, 1, 0, 0);
        }

        using (var pass = BeginPass(commands, "IndirectDenoise", _resultView!, new Color(0, 0, 0, 1),
                   timer?.Pass(RenderPassNames.IndirectLight)))
        {
            pass.SetPipeline(_denoisePipeline);
            pass.SetBindGroup(0, _denoiseBindGroup);
            pass.Draw(3, 1, 0, 0);
        }

        commands.CopyTextureToTexture(new TexelCopyTextureInfo { Texture = depth.Tex },
            new TexelCopyTextureInfo { Texture = _previousDepth! }, new Extent3D(width, height, 1));
        _hasPreviousDepth = true;
        _previousDepthParams = (projection.M43, projection.M33);

        commands.FinishAndSubmit(queue);
        return true;
    }

    private static RenderPassEncoder BeginPass(CommandEncoder commands, string label, TextureView target,
        Color clear, PassTimestampWrites? timestamps) =>
        commands.BeginRenderPass(new RenderPassDescriptor
        {
            Label = label,
            TimestampWrites = timestamps,
            ColorAttachments =
            [
                new RenderPassColorAttachment
                {
                    View = target, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = clear,
                },
            ],
        });

    private void EnsureTargets(u32 width, u32 height)
    {
        if (_resultView is not null && _size == (width, height)) return;

        ReleaseTargets();
        var device = _loader.Gpu.Device;
        _noisy = device.CreateTexture(Descriptor("Indirect Light Noisy", (width + 1) / 2, (height + 1) / 2));
        _result = device.CreateTexture(Descriptor("Indirect Light", width, height));
        _noisyView = _noisy.CreateView();
        _resultView = _result.CreateView();
        _previousDepth = device.CreateTexture(new TextureDescriptor
        {
            Label = "Indirect Light Previous Depth",
            Usage = TextureUsage.CopyDst | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(width, height, 1),
            Format = TextureFormat.Depth32Float,
            MipLevelCount = 1,
            SampleCount = 1,
        });
        _previousDepthView = _previousDepth.CreateView();
        _size = (width, height);
        // The previous frame's color and depth had another size; skip reprojection until a new frame has been copied.
        _previousViewProjection = null;
        _hasPreviousDepth = false;

        static TextureDescriptor Descriptor(string label, u32 width, u32 height) => new()
        {
            Label = label,
            Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(width, height, 1),
            Format = ResultFormat,
            MipLevelCount = 1,
            SampleCount = 1,
        };
    }

    private void ReleaseTargets()
    {
        if (_bitmaskBindGroup is not null) _loader.Retire(_bitmaskBindGroup);
        if (_denoiseBindGroup is not null) _loader.Retire(_denoiseBindGroup);
        (_bitmaskBindGroup, _bitmaskKey, _denoiseBindGroup, _denoiseKey) = (null, null, null, null);
        if (_noisyView is not null) _loader.Retire(_noisyView);
        if (_resultView is not null) _loader.Retire(_resultView);
        if (_previousDepthView is not null) _loader.Retire(_previousDepthView);
        if (_noisy is not null) _loader.Retire(_noisy);
        if (_result is not null) _loader.Retire(_result);
        if (_previousDepth is not null) _loader.Retire(_previousDepth);
        (_noisy, _noisyView, _result, _resultView, _previousDepth, _previousDepthView) =
            (null, null, null, null, null, null);
        _hasPreviousDepth = false;
    }

    public bool IsUpToDate(IVisibilityBitmaskShader bitmaskShader, IIndirectDenoiseShader denoiseShader,
        IColorDownsampleShader downsampleShader) => _bitmaskShader == bitmaskShader &&
                                                    _denoiseShader == denoiseShader &&
                                                    _previousColors.IsUpToDate(downsampleShader);

    public void Dispose()
    {
        ReleaseTargets();
        _previousColors.Dispose();
        if (_bitmaskBindGroup is not null) _loader.Retire(_bitmaskBindGroup);
        if (_denoiseBindGroup is not null) _loader.Retire(_denoiseBindGroup);
        _loader.Retire(_bitmaskPipeline);
        _loader.Retire(_denoisePipeline);
        _loader.Retire(_bitmaskLayout);
        _loader.Retire(_denoiseLayout);
        _bitmaskUniforms.Dispose();
        _denoiseUniforms.Dispose();
    }
}
