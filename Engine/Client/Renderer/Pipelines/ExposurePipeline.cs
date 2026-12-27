using System.Runtime.CompilerServices;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

internal readonly record struct ExposureShaders(ILuminanceHistogramShader Histogram, IExposureShader Exposure)
{
    public static ExposureShaders From(IShaderManager shaders) =>
        new(shaders.GetCurrentShader<ILuminanceHistogramShader>(), shaders.GetCurrentShader<IExposureShader>());
}

/// <param name="Exposure">What the picture is multiplied with.</param>
/// <param name="Luminance">How bright the picture is on average without that.</param>
/// <param name="Target">The exposure it is moving towards.</param>
public readonly record struct ExposureReading(f32 Exposure, f32 Luminance, f32 Target);

/// <summary>
/// Holds the exposure on the GPU and adjusts it to the picture. The scene is multiplied with it when it is merged, so
/// everything after that works on colors as bright as they will be seen; what a frame measures counts from the next on.
/// </summary>
[ExcludeFromInterception] // No per-call instrumentation in the frame's inner steps.
internal sealed class ExposurePipeline : IDisposable
{
    private const u32 Bins = 256;
    private const u32 PixelsPerGroup = 16; // Groups of 8x8 that take every other pixel.

    private static readonly u64 StateSize = (u64)Unsafe.SizeOf<ExposureState>();

    private readonly ResourceManager _loader;
    private readonly ExposureShaders _shaders;
    private readonly BindGroupLayout _histogramLayout, _exposureLayout;
    private readonly ComputePipeline _histogramPipeline, _exposurePipeline;
    private readonly AjivaBuffer<ExposureShader.ExposureUniforms> _uniforms;
    private readonly Buffer _histogram, _readback;
    private readonly BindGroup _exposureGroup;
    private BindGroup? _histogramGroup;
    private TextureView? _scene;
    private bool _adjusts; // Whether the GPU has the say over the exposure.
    private Task<MapAsyncStatus>? _reading;

    /// <summary>Forces the next frame to snap exposure to the new scene instead of adapting from the previous world.</summary>
    public void ResetHistory() => _adjusts = false;

    public ExposurePipeline(ResourceManager loader, ExposureShaders shaders)
    {
        (_loader, _shaders) = (loader, shaders);
        var device = loader.Gpu.Device;
        _histogramLayout = shaders.Histogram.CreateBindGroupLayout0(device);
        _exposureLayout = shaders.Exposure.CreateBindGroupLayout0(device);
        using (var layout = shaders.Histogram.CreatePipelineLayout(device, _histogramLayout))
        using (var module = shaders.Histogram.CreateShaderModule(device))
            _histogramPipeline = CreatePipeline("Luminance Histogram", layout, module, shaders.Histogram.ComputeEntryPoint);
        using (var layout = shaders.Exposure.CreatePipelineLayout(device, _exposureLayout))
        using (var module = shaders.Exposure.CreateShaderModule(device))
            _exposurePipeline = CreatePipeline("Exposure", layout, module, shaders.Exposure.ComputeEntryPoint);

        _uniforms = loader.CreateBuffer<ExposureShader.ExposureUniforms>(BufferUsage.Uniform | BufferUsage.CopyDst, 1,
            "Exposure Uniforms");
        _histogram = CreateBuffer("Luminance Histogram", BufferUsage.Storage, Bins * sizeof(u32));
        State = CreateBuffer("Exposure",
            BufferUsage.Storage | BufferUsage.Uniform | BufferUsage.CopyDst | BufferUsage.CopySrc, StateSize);
        _readback = CreateBuffer("Exposure Reading", BufferUsage.MapRead | BufferUsage.CopyDst, StateSize);
        _exposureGroup = shaders.Exposure.CreateBindGroup0(device, _exposureLayout, _uniforms.Buffer, _histogram, State,
            ubOffset: _uniforms.OffsetBytes, ubSize: _uniforms.Size);

        Buffer CreateBuffer(string label, BufferUsage usage, u64 size) =>
            device.CreateBuffer(new BufferDescriptor { Label = label, Usage = usage, Size = size });

        ComputePipeline CreatePipeline(string label, PipelineLayout layout, ShaderModule module, string entryPoint) =>
            device.CreateComputePipelineSync(new ComputePipelineDescriptor
            {
                Label = label, Layout = layout, Compute = new ComputeState { Module = module, EntryPoint = entryPoint },
            });
    }

    /// <summary>An <see cref="ExposureState"/>, to bind as a uniform.</summary>
    public Buffer State { get; }

    /// <summary>What the GPU chose a few frames ago, once <see cref="Read"/> was called.</summary>
    public ExposureReading? Latest { get; private set; }

    /// <summary>Makes sure there is an exposure. Call before the frame's first use of <see cref="State"/>.</summary>
    public void Prepare(Queue queue, AutoExposure settings, f32 manual)
    {
        if (settings.Enabled && _adjusts) return;
        // Starting from here also when it is switched on, so the picture doesn't jump.
        _adjusts = settings.Enabled;
        var state = new ExposureState { Exposure = manual, Target = manual };
        queue.WriteBuffer(State, 0, new ReadOnlySpan<ExposureState>(ref state));
    }

    /// <summary>Records measuring the picture and choosing the next frame's exposure.</summary>
    /// <param name="scene">Multiplied with the current exposure.</param>
    public void Adjust(CommandEncoder commands, Queue queue, TextureView scene, u32 width, u32 height,
        AutoExposure settings, f32 manual, f32 deltaTime, PassTimestampWrites? timestamps)
    {
        if (!settings.Enabled) return;
        var least = Math.Max(settings.Least, 1e-4f);
        var uniforms = new ExposureShader.ExposureUniforms
        {
            Manual = Math.Max(manual, 1e-4f),
            Strength = Math.Clamp(settings.Strength, 0, 1),
            Compensation = MathF.Pow(2, settings.Compensation),
            Least = least,
            Most = Math.Max(settings.Most, least),
            Brighten = Share(settings.BrightenSeconds),
            Darken = Share(settings.DarkenSeconds),
        };
        queue.WriteBuffer(_uniforms.Buffer, _uniforms.OffsetBytes,
            new ReadOnlySpan<ExposureShader.ExposureUniforms>(ref uniforms));
        if (!ReferenceEquals(_scene, scene))
        {
            if (_histogramGroup is not null) _loader.Retire(_histogramGroup);
            _histogramGroup = _shaders.Histogram.CreateBindGroup0(_loader.Gpu.Device, _histogramLayout, scene, State,
                _histogram);
            _scene = scene;
        }

        using var pass = commands.BeginComputePass(new ComputePassDescriptor
            { Label = "Exposure", TimestampWrites = timestamps });
        pass.SetPipeline(_histogramPipeline);
        pass.SetBindGroup(0, _histogramGroup!);
        pass.DispatchWorkgroups((width + PixelsPerGroup - 1) / PixelsPerGroup, (height + PixelsPerGroup - 1) / PixelsPerGroup, 1);
        pass.SetPipeline(_exposurePipeline);
        pass.SetBindGroup(0, _exposureGroup);
        pass.DispatchWorkgroups(1, 1, 1);

        f32 Share(f32 seconds) => seconds <= 0 ? 1 : 1 - MathF.Exp(-deltaTime / seconds);
    }

    /// <summary>
    /// Takes a reading that arrived into <see cref="Latest"/> and asks for the next, without waiting. Call after the
    /// frame was submitted.
    /// </summary>
    public void Read(Queue queue)
    {
        if (_reading is { } reading)
        {
            if (!reading.IsCompleted) return;
            _reading = null;
            if (reading.Result != MapAsyncStatus.Success)
                throw new InvalidOperationException($"Mapping the exposure failed with {reading.Result}.");
            _readback.GetConstMappedRange<ExposureState>(0, 1, state =>
                Latest = new ExposureReading(state[0].Exposure, state[0].Luminance, state[0].Target));
            _readback.Unmap();
        }

        using (var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor { Label = "Exposure Reading" }))
        {
            commands.CopyBufferToBuffer(State, 0, _readback, 0, StateSize);
            commands.FinishAndSubmit(queue);
        }

        _reading = _readback.MapAsync(MapMode.Read);
    }

    public bool IsUpToDate(ExposureShaders shaders) => _shaders == shaders;

    public void Dispose()
    {
        if (_histogramGroup is not null) _loader.Retire(_histogramGroup);
        _loader.Retire(_exposureGroup);
        _loader.Retire(_histogramPipeline);
        _loader.Retire(_exposurePipeline);
        _loader.Retire(_histogramLayout);
        _loader.Retire(_exposureLayout);
        _loader.Retire(_histogram);
        _loader.Retire(State);
        _loader.Retire(_readback);
        _uniforms.Dispose();
    }
}
