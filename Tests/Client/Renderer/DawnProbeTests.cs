using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Microsoft.Extensions.Logging;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>
/// End-to-end GPU smoke test for Dawn compute + render pass readback and handle leak tracking,
/// exercising the generated <see cref="ObjectSamplingShader"/> layouts.
/// </summary>
public sealed class DawnProbeTests
{
    [Fact]
    public async Task ObjectSamplingShader_ReadsBackExpectedValuesWithoutHandleLeaks()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("The Dawn probe currently targets Windows D3D12.");

        var cancellationToken = TestContext.Current.CancellationToken;
        var options = new GpuOptions
        {
            Backend = BackendType.D3D12,
            TrackAllocations = true,
            BreakOnGpuError = false,
        };
        var logger = new ProbeLogger();

        GpuContext context;
        try
        {
            context = await GpuContext.CreateAsync(options, logger, cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("adapter", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip($"No Dawn GPU adapter available: {ex.Message}");
            return;
        }

        using (context)
            await ReadBackObjectSampleAsync(context.Device, logger.Errors, options.StartupTimeout, cancellationToken);
    }

    private static async Task ReadBackObjectSampleAsync(
        Device device, ConcurrentQueue<string> errors, TimeSpan timeout, CancellationToken cancellationToken)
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
            Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
        });
        using var depth = depthTexture.CreateView();
        using var ids = device.CreateTexture(new TextureDescriptor
        {
            Size = extent,
            Format = TextureFormat.RG32Uint,
            Usage = TextureUsage.TextureBinding | TextureUsage.CopyDst,
        });
        using var idsView = ids.CreateView();
        queue.WriteTexture<uint>(new TexelCopyTextureInfo { Texture = ids }, (ReadOnlySpan<uint>)[objectId, instanceId],
            new TexelCopyBufferLayout { BytesPerRow = 2 * sizeof(uint), RowsPerImage = 1 }, extent);

        var resultSize = (uint)Unsafe.SizeOf<ObjectSamplingShader.Result>();
        using var input = device.CreateBuffer(new BufferDescriptor
        {
            Size = (uint)Unsafe.SizeOf<ObjectSamplingShader.Input>(),
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
        });
        queue.WriteBuffer<ObjectSamplingShader.Input>(input, 0, (ReadOnlySpan<ObjectSamplingShader.Input>)[default]);
        using var resultBuffer = device.CreateBuffer(new BufferDescriptor
        {
            Size = resultSize,
            Usage = BufferUsage.Storage | BufferUsage.CopySrc,
        });
        using var readback = device.CreateBuffer(new BufferDescriptor
        {
            Size = resultSize,
            Usage = BufferUsage.MapRead | BufferUsage.CopyDst,
        });

        IObjectSamplingShader shader = new ObjectSamplingShader();
        using var layout = shader.CreateBindGroupLayout0(device);
        using var pipelineLayout = shader.CreatePipelineLayout(device, layout);
        using var module = shader.CreateShaderModule(device);
        using var pipeline = device.CreateComputePipelineSync(new ComputePipelineDescriptor
        {
            Layout = pipelineLayout,
            Compute = new() { Module = module, EntryPoint = shader.ComputeEntryPoint },
        });
        using var bindings = shader.CreateBindGroup0(device, layout, input, resultBuffer, depth, idsView);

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
                    DepthClearValue = depthValue,
                },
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

        var (validationError, validationMessage) = await device.PopErrorScopeAsync().WaitAsync(timeout, cancellationToken);
        Assert.True(validationError == ErrorType.NoError, $"Dawn validation failed: {validationMessage}");

        var status = await readback.MapAsync(MapMode.Read, 0, resultSize).WaitAsync(timeout, cancellationToken);
        Assert.True(errors.IsEmpty, $"Dawn errors: {string.Join(Environment.NewLine, errors)}");
        Assert.Equal(MapAsyncStatus.Success, status);

        var result = default(ObjectSamplingShader.Result);
        try
        {
            readback.GetConstMappedRange<ObjectSamplingShader.Result>(0, 1, values => result = values[0]);
        }
        finally
        {
            readback.Unmap();
        }

        Assert.Equal(objectId, result.ObjectId);
        Assert.Equal(instanceId, result.InstanceId);
        Assert.Equal(depthValue, result.Depth);
    }

    private sealed class ProbeLogger : ILogger<GpuContext>
    {
        public ConcurrentQueue<string> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Errors.Enqueue(formatter(state, exception));
        }
    }
}
