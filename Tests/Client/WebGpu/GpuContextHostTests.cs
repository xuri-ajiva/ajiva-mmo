using Engine.Client.WebGpu;
using Xunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WebGpuSharp;

namespace Tests.Client.WebGpu;

/// <summary>Not beside other tests: one counts the GPU objects of the whole process.</summary>
[CollectionDefinition(nameof(GpuContextHostTests), DisableParallelization = true)]
[Collection(nameof(GpuContextHostTests))]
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
            new("Gpu:EnabledToggles:1", "dump_shaders"),
            new("Gpu:DisabledToggles:0", "use_dxc"),
            new("Gpu:BackendValidation", "Partial"),
            new("Gpu:StartupTimeout", "00:00:05")).Build();

        var options = host.Services.GetRequiredService<GpuOptions>();

        Assert.Equal(BackendType.Vulkan, options.Backend);
        Assert.Equal(PresentMode.Mailbox, options.PresentMode);
        Assert.Equal(SurfaceColorDepth.EightBit, options.SurfaceColorDepth);
        Assert.True(options.TrackAllocations);
        Assert.Equal(["allow_unsafe_apis", "dump_shaders"], options.EnabledToggles);
        Assert.Equal(["use_dxc"], options.DisabledToggles);
        Assert.Equal(DawnBackendValidationLevel.Partial, options.BackendValidation);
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

    [Fact]
    public async Task BackendValidation_ShimCreatesTheVulkanDeviceAndPreservesInstanceToggles()
    {
        var options = new GpuOptions { Backend = BackendType.Vulkan };
        FeatureName[] baselineFeatures;
        using (var baseline = await CreateAvailableContextAsync(options))
            baselineFeatures = baseline.Adapter.GetFeatures();

        using var context = await GpuContext.CreateAsync(
            options with { BackendValidation = DawnBackendValidationLevel.Partial, EnabledToggles = ["allow_unsafe_apis"] },
            new ListLogger<GpuContext>(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(BackendType.Vulkan, context.AdapterInfo.BackendType);
        Assert.NotEmpty(context.Adapter.GetFeatures().Except(baselineFeatures));
        Assert.False(context.IsLost);
    }

    [Fact]
    public async Task DawnDeviceLogging_ReachesTheContextLogger()
    {
        Assert.SkipWhen(OperatingSystem.IsBrowser(), "Requires native Dawn.");
        var options = new GpuOptions { EnabledToggles = ["dump_shaders"] };
        var shaderLog = new TaskCompletionSource<LogLevel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lostLog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new ListLogger<GpuContext>((level, message) =>
        {
            if (message.StartsWith("Dawn: ", StringComparison.Ordinal) &&
                message.Contains("verify_dawn_logging", StringComparison.Ordinal))
                shaderLog.TrySetResult(level);
            if (message == "GPU device released (Destroyed)")
                lostLog.TrySetResult();
        });

        var cancellationToken = TestContext.Current.CancellationToken;
        using var context = await CreateAvailableContextAsync(options, logger);
        using (context.Device.CreateShaderModuleWGSL(new ShaderModuleWGSLDescriptor
               {
                   Code = "@compute @workgroup_size(1) fn verify_dawn_logging() {}",
               }))
        {
            Assert.Equal(LogLevel.Information, await shaderLog.Task.WaitAsync(options.StartupTimeout, cancellationToken));
        }

        context.Device.Destroy();
        await lostLog.Task.WaitAsync(options.StartupTimeout, cancellationToken);
        Assert.Throws<InvalidOperationException>(() => context.Device.SetLoggingCallback((_, _) => { }));
    }

    [Theory]
    [InlineData(BackendType.D3D12)]
    [InlineData(BackendType.Vulkan)]
    public async Task AdapterDiagnostics_ReportsBackendPropertiesWhenAdvertised(BackendType backend)
    {
        var logger = new ListLogger<GpuContext>();
        using var context = await CreateAvailableContextAsync(new GpuOptions { Backend = backend }, logger);
        var adapter = context.Adapter;
        var diagnostics = adapter.GetDiagnostics();
        Assert.Equal((bool)adapter.HasFeature((FeatureName)0x00050014), diagnostics.MemoryHeaps is not null);
        Assert.Equal((bool)adapter.HasFeature((FeatureName)0x00050015), diagnostics.D3DShaderModel.HasValue);
        Assert.Equal((bool)adapter.HasFeature((FeatureName)0x00050016), diagnostics.VulkanDriverVersion.HasValue);
        Assert.Equal((bool)adapter.HasFeature((FeatureName)0x00050017),
            adapter.GetFormatCapabilities(TextureFormat.BGRA8Unorm).HasValue);
        if (diagnostics.D3DShaderModel.HasValue)
            Assert.Contains(logger.Entries, entry => entry.Message.StartsWith("GPU D3D shader model", StringComparison.Ordinal));
        if (diagnostics.VulkanDriverVersion.HasValue)
            Assert.Contains(logger.Entries, entry => entry.Message.StartsWith("GPU Vulkan driver version", StringComparison.Ordinal));
    }

    [Fact]
    public void WgslLanguageFeatures_ListAndIndividualQueriesAgree()
    {
        using var instance = WebGPU.CreateInstance();
        Assert.NotNull(instance);
        var reportedFeatures = instance.GetWGSLLanguageFeatures();
        Assert.NotEmpty(reportedFeatures);
        foreach (var feature in Enum.GetValues<WGSLLanguageFeatureName>())
            Assert.Equal(reportedFeatures.Contains(feature), (bool)instance.HasWGSLLanguageFeature(feature));
    }

    [Fact]
    public async Task HtmlCanvas_NativeDawnRejectsTheSurface()
    {
        Assert.SkipWhen(OperatingSystem.IsBrowser(), "Requires native Dawn.");
        using var context = await CreateAvailableContextAsync(new GpuOptions());
        using var surface = new SurfaceSource.HtmlCanvas("#game").CreateSurface(context.Instance, "Canvas");
        Assert.Null(surface?.GetCapabilities(context.Adapter));
    }

    private static async Task<GpuContext> CreateAvailableContextAsync(GpuOptions options, ListLogger<GpuContext>? logger = null)
    {
        try
        {
            return await GpuContext.CreateAsync(options, logger ?? new ListLogger<GpuContext>(),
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
