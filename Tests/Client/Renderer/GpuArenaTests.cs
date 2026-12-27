using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class GpuArenaTests
{
    [Fact]
    public async Task Ranges_keep_their_place_and_data_when_the_buffer_grows()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddLogging();
        builder.Services.AddMetrics();
        builder.Services.AddWebGpu(builder.Configuration, DawnFeatures.ForMultiThreadedDevice);
        builder.Services.AddSingleton<ResourceManager>();
        using var host = builder.Build();
        var gpuHost = host.Services.GetRequiredService<GpuContextHost>();
        try
        {
            await gpuHost.StartingAsync(cancellationToken);
        }
        catch (GpuUnavailableException exception)
        {
            Assert.Skip($"No compatible Dawn adapter: {exception.Message}");
            return;
        }

        try
        {
            var loader = host.Services.GetRequiredService<ResourceManager>();
            using var arena = new GpuArena<uint>(loader, "Test Arena", BufferUsage.Storage, 4);
            var before = arena.Buffer;
            var first = arena.Allocate([1, 2, 3]);
            var second = arena.Allocate([4, 5, 6, 7, 8]);

            Assert.NotSame(before, arena.Buffer);
            var data = await ReadAsync(loader.Gpu, arena.Buffer, (first, 3), (second, 5), cancellationToken);
            Assert.Equal([1, 2, 3], data.First);
            Assert.Equal([4, 5, 6, 7, 8], data.Second);
        }
        finally
        {
            host.Services.GetRequiredService<GpuRetireQueue>().Flush();
            await gpuHost.StoppedAsync(CancellationToken.None);
        }
    }

    private static async Task<(uint[] First, uint[] Second)> ReadAsync(GpuContext gpu, WebGpuSharp.Buffer source,
        (uint Offset, uint Count) first, (uint Offset, uint Count) second, CancellationToken cancellationToken)
    {
        var count = Math.Max(first.Offset + first.Count, second.Offset + second.Count);
        using var readback = gpu.Device.CreateBuffer(new BufferDescriptor
            { Size = count * sizeof(uint), Usage = BufferUsage.MapRead | BufferUsage.CopyDst });
        using (var commands = gpu.Device.CreateCommandEncoder())
        {
            commands.CopyBufferToBuffer(source, 0, readback, 0, count * sizeof(uint));
            gpu.Queue.Submit([commands.Finish()]);
        }

        Assert.Equal(MapAsyncStatus.Success, await readback.MapAsync(MapMode.Read).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
        uint[] all = [];
        readback.GetConstMappedRange<uint>(0, count, values => all = values.ToArray());
        readback.Unmap();
        return (all.AsSpan((int)first.Offset, (int)first.Count).ToArray(),
            all.AsSpan((int)second.Offset, (int)second.Count).ToArray());
    }
}
