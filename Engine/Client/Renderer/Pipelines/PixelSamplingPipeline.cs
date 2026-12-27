using System.Runtime.CompilerServices;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using GlmSharp;
using WebGpuSharp;
using Buffer = WebGpuSharp.Buffer;

namespace Engine.Client.Renderer.Pipelines;

using static ObjectSamplingShader;

/// <summary>
/// Reads the object id and depth under one pixel. A read is dispatched, then the staging buffer is mapped; the result
/// arrives a frame or two later. While a mapping is pending no new read is dispatched, because a buffer must not be
/// used by submitted commands while it is mapped or being mapped.
/// </summary>
public class PixelSamplingPipeline : IDisposable
{
    private static readonly u32 ResultSize = (u32)Unsafe.SizeOf<Result>();

    private readonly ResourceManager _loader;
    private readonly IObjectSamplingShader _shader;
    private readonly ComputePipeline _computePipeline;

    private readonly Buffer _inputBuffer;
    private readonly Buffer _resultStorageBuffer;
    private readonly Buffer _resultStagingBuffer;
    private readonly BindGroupLayout _bindGroupLayout;
    private BindGroup? _bindGroup;
    private Task<MapAsyncStatus>? _pendingMap;

    private PixelSamplingPipeline(ResourceManager loader, IObjectSamplingShader shader,
        ComputePipeline computePipeline, Buffer inputBuffer, Buffer resultStorageBuffer, Buffer resultStagingBuffer,
        BindGroupLayout bindGroupLayout)
    {
        _loader = loader;
        _shader = shader;
        _computePipeline = computePipeline;
        _inputBuffer = inputBuffer;
        _resultStorageBuffer = resultStorageBuffer;
        _resultStagingBuffer = resultStagingBuffer;
        _bindGroupLayout = bindGroupLayout;
    }

    public static PixelSamplingPipeline Create(ResourceManager loader, IObjectSamplingShader shader)
    {
        var device = loader.Gpu.Device;

        var inputBuffer = device.CreateBuffer(new BufferDescriptor
        {
            Label = "PixelReader.InputBuffer",
            Usage = BufferUsage.CopyDst | BufferUsage.Uniform,
            Size = (u32)Unsafe.SizeOf<Input>(),
        });
        var resultStorageBuffer = device.CreateBuffer(new BufferDescriptor
        {
            Label = "PixelReader.ResultStorageBuffer",
            Usage = BufferUsage.Storage | BufferUsage.CopySrc,
            Size = ResultSize,
        });
        var resultStagingBuffer = device.CreateBuffer(new BufferDescriptor
        {
            Label = "PixelReader.ResultStagingBuffer",
            Usage = BufferUsage.CopyDst | BufferUsage.MapRead,
            Size = ResultSize,
        });

        var bindGroupLayout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, bindGroupLayout);
        using var module = shader.CreateShaderModule(device);

        var computePipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Label = "PixelReader",
            Layout = pipelineLayout,
            Compute = new ComputeState { Module = module, EntryPoint = shader.ComputeEntryPoint }
        });

        return new PixelSamplingPipeline(loader, shader, computePipeline, inputBuffer, resultStorageBuffer,
            resultStagingBuffer, bindGroupLayout);
    }

    /// <summary>Samples <paramref name="pixelPosition"/>, unless the previous sample is still being read back.</summary>
    public void DispatchPixelRead(Queue queue, uvec2 pixelPosition, TextureView depthTexture,
        TextureView objectTextureView)
    {
        if (_pendingMap is not null) return;

        var ubInput = new Input
        {
            PixelPos = pixelPosition,
        };

        queue.WriteBuffer(_inputBuffer, 0, new ReadOnlySpan<Input>(ref ubInput));

        if (_bindGroup is not null) _loader.Retire(_bindGroup);
        _bindGroup = _shader.CreateBindGroup0(_loader.Gpu.Device, _bindGroupLayout, _inputBuffer,
            _resultStorageBuffer, depthTexture, objectTextureView);

        using var commands = _loader.Gpu.Device.CreateCommandEncoder(new CommandEncoderDescriptor
        {
            Label = "PixelReaderCommandEncoder"
        });
        using (var pass = commands.BeginComputePass(new ComputePassDescriptor { Label = "PixelReaderPass" }))
        {
            pass.SetPipeline(_computePipeline);
            pass.SetBindGroup(0, _bindGroup);
            pass.DispatchWorkgroups(1, 1, 1);
        }

        commands.CopyBufferToBuffer(_resultStorageBuffer, 0, _resultStagingBuffer, 0, ResultSize);
        commands.FinishAndSubmit(queue);

        _pendingMap = _resultStagingBuffer.MapAsync(MapMode.Read, 0, ResultSize);
    }

    /// <summary>Returns the newest sample once its read-back has finished, and null while none is ready.</summary>
    public Result? TryReadResult()
    {
        if (_pendingMap is not { IsCompleted: true } mapping) return null;
        _pendingMap = null;

        if (!mapping.IsCompletedSuccessfully || mapping.Result != MapAsyncStatus.Success)
        {
            _loader.Logger.LogError(mapping.Exception, "Mapping the pixel read-back buffer failed with {Status}",
                mapping.IsCompletedSuccessfully ? mapping.Result : null);
            return null;
        }

        try
        {
            var result = default(Result);
            _resultStagingBuffer.GetConstMappedRange<Result>(0, 1, values => result = values[0]);
            return result;
        }
        finally
        {
            _resultStagingBuffer.Unmap();
        }
    }

    public void Dispose()
    {
        if (_bindGroup is not null) _loader.Retire(_bindGroup);
        _loader.Retire(_computePipeline);
        _loader.Retire(_bindGroupLayout);
        _loader.Retire(_inputBuffer);
        _loader.Retire(_resultStorageBuffer);
        _loader.Retire(_resultStagingBuffer);
    }

    public bool IsUpToDate(IObjectSamplingShader objectSamplingShader) => _shader == objectSamplingShader;
}
