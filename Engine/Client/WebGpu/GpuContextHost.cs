using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WebGpuSharp;

namespace Engine.Client.WebGpu;

/// <summary>Device features the client cannot run without, declared by whoever registers the GPU services.</summary>
public sealed record class GpuRequirements(IReadOnlyList<FeatureName> Features);

/// <summary>
/// Creates the <see cref="GpuContext"/> before other hosted services start and tears the GPU down after they all
/// stopped: pending retirements first, then leak reports, then the device.
/// </summary>
public sealed class GpuContextHost(
    GpuOptions options,
    GpuRequirements requirements,
    GpuRetireQueue retireQueue,
    GpuLeakReporter leakReporter,
    ILogger<GpuContext> logger) : IHostedLifecycleService
{
    private GpuContext? _context;

    public GpuContext Context =>
        _context ?? throw new InvalidOperationException("The GPU context is created when the host starts.");

    public async Task StartingAsync(CancellationToken cancellationToken) =>
        _context = await GpuContext.CreateAsync(options, logger, requirements.Features, cancellationToken);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        retireQueue.Dispose();
        _context?.Dispose();
        _context = null;
        // The runtime does not have to run finalizers at exit; collecting here makes undisposed objects show up as
        // leak reports while logging still works.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        leakReporter.ReportLeaks();
        return Task.CompletedTask;
    }
}

public static class GpuServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the GPU backend: options from the <c>Gpu</c> section, the context and its host, the retire and upload queues
        /// and the leak reporter. <see cref="GpuContext"/> resolves only after the host has started.
        /// </summary>
        public IServiceCollection AddWebGpu(IConfiguration configuration, params IReadOnlyList<FeatureName> requiredFeatures)
        {
            services.AddSingleton(configuration.GetSection(GpuOptions.SectionName).Get<GpuOptions>() ?? new GpuOptions());
            services.AddSingleton(new GpuRequirements(requiredFeatures));
            services.AddSingleton<GpuRetireQueue>();
            services.AddSingleton(provider =>
            {
                var options = provider.GetRequiredService<GpuOptions>();
                return new GpuUploadQueue
                {
                    Pacing = options.UploadPacing,
                    MaxUploadsPerFrame = options.MaxUploadsPerFrame,
                    MaxBytesPerFrame = options.MaxUploadBytesPerFrame,
                };
            });
            services.AddSingleton<GpuLeakReporter>();
            services.AddSingleton<GpuContextHost>();
            services.AddHostedService(provider => provider.GetRequiredService<GpuContextHost>());
            services.AddSingleton(provider => provider.GetRequiredService<GpuContextHost>().Context);
            return services;
        }
    }
}
