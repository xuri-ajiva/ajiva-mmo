using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Client.WebGpu;
using Client.Wgsl;
using Microsoft.Extensions.Logging;
using WebGpuSharp;

BackendType? backend = args switch
{
    [] or ["--backend", "d3d12"] => BackendType.D3D12,
    ["--backend", "vulkan"] => BackendType.Vulkan,
    _ => null,
};
if (backend is null)
{
    Console.Error.WriteLine("Usage: Client.WebGpu.DawnProbe [--backend d3d12|vulkan]");
    return 2;
}

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("The Dawn probe is only built for Windows so far.");
    return 2;
}

await RunProbeAsync(backend.Value);

// Everything the probe created is disposed by now. Anything the finalizers still find is a leak, either in the probe
// or in the wrapper library itself.
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();

var leaks = 0;
while (WebGpuSafeHandle.TryDequeueLeak(out var leak))
{
    leaks++;
    Console.Error.WriteLine($"Leaked {leak.HandleType.Name} 0x{leak.Address:X}, created at:{Environment.NewLine}{leak.AllocationStackTrace}");
}

var live = WebGpuSafeHandle.GetTotalActiveHandles();
Console.WriteLine($"Live handles after dispose: {live}, finalizer leaks: {leaks}");
return live == 0 && leaks == 0 ? 0 : 1;

static async Task RunProbeAsync(BackendType backend)
{
    var options = new GpuOptions { Backend = backend, TrackAllocations = true, BreakOnGpuError = false };
    var logger = new ProbeLogger();
    using var context = await GpuContext.CreateAsync(options, logger);
    await ReadBackObjectSampleAsync(context.Device, logger.Errors, options.StartupTimeout);
}

static async Task ReadBackObjectSampleAsync(Device device, ConcurrentQueue<string> errors, TimeSpan timeout)
{
    device.PushErrorScope(ErrorFilter.Validation);
    const uint objectId = 42;
    const uint instanceId = 17;
    const float depthValue = 0.25f;
    var extent = new Extent3D(1, 1, 1);
    var queue = device.GetQueue();

    using var depthTexture = device.CreateTexture(new TextureDescriptor
    {
        Size = extent,
        Format = TextureFormat.Depth32Float,
        Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding
    });
    using var depth = depthTexture.CreateView();
    using var ids = device.CreateTexture(new TextureDescriptor
    {
        Size = extent,
        Format = TextureFormat.RG32Uint,
        Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst
    });
    using var idsView = ids.CreateView();
    queue.WriteTexture<uint>(new TexelCopyTextureInfo { Texture = ids }, (ReadOnlySpan<uint>)[objectId, instanceId],
        new TexelCopyBufferLayout { BytesPerRow = 2 * sizeof(uint), RowsPerImage = 1 }, extent);

    var resultSize = (uint)Unsafe.SizeOf<ObjectSamplingShader.Result>();
    using var input = device.CreateBuffer(new BufferDescriptor
    {
        Size = (uint)Unsafe.SizeOf<ObjectSamplingShader.Input>(),
        Usage = BufferUsage.Uniform | BufferUsage.CopyDst
    });
    queue.WriteBuffer<ObjectSamplingShader.Input>(input, 0, (ReadOnlySpan<ObjectSamplingShader.Input>)[default]);
    using var resultBuffer = device.CreateBuffer(new BufferDescriptor
    {
        Size = resultSize,
        Usage = BufferUsage.Storage | BufferUsage.CopySrc
    });
    using var readback = device.CreateBuffer(new BufferDescriptor
    {
        Size = resultSize,
        Usage = BufferUsage.MapRead | BufferUsage.CopyDst
    });

    IWgslShader shader = new ObjectSamplingShader();
    using var module = device.CreateShaderModuleWGSL(new ShaderModuleWGSLDescriptor { Code = shader.ShaderSource });
    using var pipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
    {
        Compute = new() { Module = module, EntryPoint = "main" }
    });
    using var layout = pipeline.GetBindGroupLayout(0);
    using var bindings = device.CreateBindGroup(new BindGroupDescriptor
    {
        Layout = layout,
        Entries =
        [
            new() { Binding = 0, Buffer = input },
            new() { Binding = 1, Buffer = resultBuffer },
            new() { Binding = 2, TextureView = depth },
            new() { Binding = 3, TextureView = idsView }
        ]
    });

    using (var commands = device.CreateCommandEncoder())
    {
        using (commands.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [],
            DepthStencilAttachment = new()
            {
                View = depth,
                DepthLoadOp = LoadOp.Clear,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = depthValue
            }
        }))
        {
        }

        using (var compute = commands.BeginComputePass())
        {
            compute.SetPipeline(pipeline);
            compute.SetBindGroup(0, bindings);
            compute.DispatchWorkgroups(1);
        }

        commands.CopyBufferToBuffer(resultBuffer, 0, readback, 0, resultSize);
        using var commandBuffer = commands.Finish();
        queue.Submit(commandBuffer);
    }

    var (validationError, validationMessage) = await device.PopErrorScopeAsync().WaitAsync(timeout);
    if (validationError != ErrorType.NoError)
        throw new InvalidOperationException($"Dawn validation failed: {validationMessage}");

    var status = await readback.MapAsync(MapMode.Read, 0, resultSize).WaitAsync(timeout);
    if (!errors.IsEmpty)
        throw new InvalidOperationException($"Dawn validation failed: {string.Join(Environment.NewLine, errors)}");
    if (status != MapAsyncStatus.Success)
        throw new InvalidOperationException($"Dawn readback failed with {status}.");

    var result = default(ObjectSamplingShader.Result);
    try
    {
        readback.GetConstMappedRange<ObjectSamplingShader.Result>(0, 1, values => result = values[0]);
    }
    finally
    {
        readback.Unmap();
    }

    if (result.ObjectId != objectId || result.InstanceId != instanceId || result.Depth != depthValue)
    {
        throw new InvalidOperationException(
            $"Unexpected pixel readback (object {result.ObjectId}, instance {result.InstanceId}, depth {result.Depth}).");
    }

    Console.WriteLine($"Dawn readback passed (object {result.ObjectId}, instance {result.InstanceId}, depth {result.Depth}).");
}

/// <summary>Prints what GpuContext logs and keeps its errors, so uncaptured GPU errors fail the probe.</summary>
sealed class ProbeLogger : ILogger<GpuContext>
{
    public ConcurrentQueue<string> Errors { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        var message = formatter(state, exception);
        Console.WriteLine($"[{logLevel}] {message}");
        if (logLevel >= LogLevel.Error) Errors.Enqueue(message);
    }
}
