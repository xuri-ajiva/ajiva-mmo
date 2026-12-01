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
            new("Gpu:EnabledToggles:0", "allow_unsafe_apis"),
            new("Gpu:EnabledToggles:1", "enable_backend_validation"),
            new("Gpu:DisabledToggles:0", "dump_shaders"),
            new("Gpu:StartupTimeout", "00:00:05")).Build();

        var options = host.Services.GetRequiredService<GpuOptions>();

        Assert.Equal(BackendType.Vulkan, options.Backend);
        Assert.Equal(PresentMode.Mailbox, options.PresentMode);
        Assert.Equal(SurfaceColorDepth.EightBit, options.SurfaceColorDepth);
        Assert.True(options.TrackAllocations);
        Assert.Equal(["allow_unsafe_apis", "enable_backend_validation"], options.EnabledToggles);
        Assert.Equal(["dump_shaders"], options.DisabledToggles);
        Assert.Equal(TimeSpan.FromSeconds(5), options.StartupTimeout);
    }

    [Fact]
    public void Context_BeforeStart_Throws()
    {
        using var host = CreateBuilder().Build();
        Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<GpuContext>());
    }

    [Fact]
    public async Task AllowUnsafeApis_ExposesAdditionalAdapterFeatures()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var options = new GpuOptions();
        FeatureName[] baselineFeatures;
        using (var baseline = await CreateAvailableContextAsync(options))
        {
            baselineFeatures = baseline.Adapter.GetFeatures();
            options = options with { Backend = baseline.AdapterInfo.BackendType };
        }

        using (var enabled = await GpuContext.CreateAsync(
                   options with { EnabledToggles = ["allow_unsafe_apis"] },
                   new ListLogger<GpuContext>(), cancellationToken: cancellationToken))
        {
            var experimentalFeatures = enabled.Adapter.GetFeatures().Except(baselineFeatures).ToArray();
            Assert.NotEmpty(experimentalFeatures);
            Assert.False(enabled.IsLost);

            using var adapter = await enabled.Instance.RequestAdapterAsync(new RequestAdapterOptions
                {
                    BackendType = options.Backend,
                    PowerPreference = options.PowerPreference,
                    CompatibleSurface = null!,
                })
                .WaitAsync(options.StartupTimeout, cancellationToken);
            Assert.NotNull(adapter);

            var error = await Assert.ThrowsAsync<WebGPUException>(async () =>
            {
                using var rejectedDevice = await adapter.RequestDeviceAsync(new DeviceDescriptor
                    {
                        RequiredFeatures = [experimentalFeatures[0]],
                        DisabledToggles = ["allow_unsafe_apis"],
                    })
                    .WaitAsync(options.StartupTimeout, cancellationToken);
            });
            Assert.Contains("allow_unsafe_apis", error.Message);
        }

        using var disabled = await GpuContext.CreateAsync(
            options with { DisabledToggles = ["allow_unsafe_apis"] },
            new ListLogger<GpuContext>(), cancellationToken: cancellationToken);
        Assert.Equal(baselineFeatures.Order(), disabled.Adapter.GetFeatures().Order());
        Assert.False(disabled.IsLost);
    }

    [Theory]
    [InlineData(BackendType.D3D12)]
    [InlineData(BackendType.Vulkan)]
    public async Task DeviceCreation_SucceedsWithBackendValidationName(BackendType backend)
    {
        var options = new GpuOptions { Backend = backend };
        using (await CreateAvailableContextAsync(options)) { }

        using var context = await GpuContext.CreateAsync(
            options with { EnabledToggles = ["enable_backend_validation"] },
            new ListLogger<GpuContext>(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(backend, context.AdapterInfo.BackendType);
        Assert.False(context.IsLost);
    }

    [Fact]
    public async Task HtmlCanvas_NativeDawnRejectsTheSurface()
    {
        Assert.SkipWhen(OperatingSystem.IsBrowser(), "Requires native Dawn.");
        using var context = await CreateAvailableContextAsync(new GpuOptions());
        using var surface = new SurfaceSource.HtmlCanvas("#game").CreateSurface(context.Instance, "Canvas");
        Assert.Null(surface?.GetCapabilities(context.Adapter));
    }

    private static async Task<GpuContext> CreateAvailableContextAsync(GpuOptions options)
    {
        try
        {
            return await GpuContext.CreateAsync(options, new ListLogger<GpuContext>(),
                cancellationToken: TestContext.Current.CancellationToken);
        }
        catch (GpuUnavailableException e)
        {
            Assert.Skip($"No usable GPU: {e.Message}");
            throw;
        }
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
