using Xunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebGpuSharp;

namespace Client.WebGpu.Tests;

public sealed class GpuContextHostTests
{
    private static HostApplicationBuilder CreateBuilder(params KeyValuePair<string, string?>[] settings)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddLogging();
        builder.Services.AddMetrics();
        builder.Services.AddWebGpu(builder.Configuration);
        return builder;
    }

    [Fact]
    public void AddWebGpu_BindsTheGpuSection()
    {
        using var host = CreateBuilder(
            new("Gpu:Backend", "Vulkan"),
            new("Gpu:PresentMode", "Mailbox"),
            new("Gpu:SurfaceColorDepth", "EightBit"),
            new("Gpu:TrackAllocations", "true"),
            new("Gpu:StartupTimeout", "00:00:05")).Build();

        var options = host.Services.GetRequiredService<GpuOptions>();

        Assert.Equal(BackendType.Vulkan, options.Backend);
        Assert.Equal(PresentMode.Mailbox, options.PresentMode);
        Assert.Equal(SurfaceColorDepth.EightBit, options.SurfaceColorDepth);
        Assert.True(options.TrackAllocations);
        Assert.Equal(TimeSpan.FromSeconds(5), options.StartupTimeout);
    }

    [Fact]
    public void Context_BeforeStart_Throws()
    {
        using var host = CreateBuilder().Build();
        Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<GpuContext>());
    }

    /// <summary>Needs a GPU: starts the real device through the host and checks that shutdown releases everything.</summary>
    [Fact]
    public async Task Host_StartsDeviceAndReleasesEverythingOnStop()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var host = CreateBuilder([new("Gpu:TrackAllocations", "true")]).Build();
        try
        {
            await host.StartAsync(cancellationToken);
        }
        catch (GpuUnavailableException e)
        {
            Assert.Skip($"No usable GPU: {e.Message}");
        }

        var context = host.Services.GetRequiredService<GpuContext>();
        var retireQueue = host.Services.GetRequiredService<GpuRetireQueue>();
        Assert.False(context.IsLost);

        var buffer = context.Device.CreateBuffer(new BufferDescriptor
        {
            Label = "RetiredBuffer",
            Size = 256,
            Usage = BufferUsage.Uniform | BufferUsage.CopyDst,
        });
        context.Queue.WriteBuffer(buffer, 0, (ReadOnlySpan<u32>)[1, 2, 3, 4]);
        retireQueue.Retire(buffer);
        Assert.False(buffer.IsDisposed);
        Assert.Equal(1, retireQueue.Flush());
        Assert.True(buffer.IsDisposed);

        await host.StopAsync(cancellationToken);

        Assert.Equal(0UL, WebGpuSafeHandle.GetTotalActiveHandles());
        Assert.Equal(0, WebGpuSafeHandle.LeakCount);
    }
}
