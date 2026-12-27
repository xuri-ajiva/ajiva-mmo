using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>A real device with a started <see cref="ResourceManager"/>. Skips the test where there is none.</summary>
internal sealed class TestGpu : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly GpuContextHost _gpuHost;

    private TestGpu(IHost host)
    {
        _host = host;
        _gpuHost = host.Services.GetRequiredService<GpuContextHost>();
    }

    public GpuContextHost ContextHost => _gpuHost;
    public ResourceManager Loader { get; private set; } = null!;
    public Device Device => Loader.Gpu.Device;
    public Queue Queue => Loader.Gpu.Queue;

    public static async Task<TestGpu> StartAsync()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddLogging();
        builder.Services.AddMetrics();
        builder.Services.AddWebGpu(builder.Configuration, DawnFeatures.ForMultiThreadedDevice);
        builder.Services.AddSingleton<ResourceManager>();
        var gpu = new TestGpu(builder.Build());
        try
        {
            await gpu._gpuHost.StartingAsync(TestContext.Current.CancellationToken);
        }
        catch (GpuUnavailableException exception)
        {
            gpu._host.Dispose();
            Assert.Skip($"No compatible Dawn adapter: {exception.Message}");
        }

        gpu.Loader = gpu._host.Services.GetRequiredService<ResourceManager>();
        await gpu.Loader.StartingAsync(TestContext.Current.CancellationToken);
        return gpu;
    }

    /// <summary>Reads a buffer created with <see cref="BufferUsage.CopySrc"/>, after everything submitted before.</summary>
    public async Task<T[]> ReadAsync<T>(WebGpuSharp.Buffer source) where T : unmanaged
    {
        var size = source.GetSize();
        using var readback = Device.CreateBuffer(new BufferDescriptor
            { Size = size, Usage = BufferUsage.MapRead | BufferUsage.CopyDst });
        using (var commands = Device.CreateCommandEncoder())
        {
            commands.CopyBufferToBuffer(source, 0, readback, 0, size);
            commands.FinishAndSubmit(Queue);
        }

        Assert.Equal(MapAsyncStatus.Success, await readback.MapAsync(MapMode.Read)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        T[] result = [];
        readback.GetConstMappedRange<byte>(0, (nuint)size,
            bytes => result = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, T>(bytes).ToArray());
        readback.Unmap();
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        await Loader.StopAsync(CancellationToken.None);
        _host.Services.GetRequiredService<GpuRetireQueue>().Flush();
        await _gpuHost.StoppedAsync(CancellationToken.None);
        _host.Dispose();
    }
}
