using System.Diagnostics;
using System.Text;
using WebGpuSharp;

namespace Engine.Client.WebGpu;

/// <summary>
/// The WebGPU instance, adapter and device the client renders with. One per process; created at startup by
/// <see cref="GpuContextHost"/> and disposed after rendering has stopped.
/// </summary>
public sealed class GpuContext : IDisposable
{
    private readonly ILogger _logger;
    private readonly GpuOptions _options;
    private int _lost;

    private GpuContext(Instance instance, Adapter adapter, ILogger logger, GpuOptions options)
    {
        Instance = instance;
        Adapter = adapter;
        AdapterInfo = adapter.GetInfo();
        _logger = logger;
        _options = options;
    }

    public Instance Instance { get; }
    public Adapter Adapter { get; }
    public AdapterInfo AdapterInfo { get; }

    // Assigned once in CreateAsync, before the context is handed out.
    public Device Device { get; private set; } = null!;

    /// <summary>The device's queue. Owned by the device; callers never dispose it.</summary>
    public Queue Queue => Device.GetQueue();

    /// <summary>True once the device was lost for a reason other than this context destroying it.</summary>
    public bool IsLost => Volatile.Read(ref _lost) != 0;

    /// <summary>
    /// Creates the instance, picks an adapter for <see cref="GpuOptions.Backend"/> and requests a device with the
    /// adapter's full limits, <paramref name="requiredFeatures"/>, and those of <see cref="GpuOptions.OptionalFeatures"/>
    /// the adapter has.
    /// </summary>
    /// <exception cref="GpuUnavailableException">No adapter matches, or it lacks a required feature.</exception>
    public static async Task<GpuContext> CreateAsync(GpuOptions options, ILogger<GpuContext> logger,
        IReadOnlyList<FeatureName>? requiredFeatures = null, CancellationToken cancellationToken = default)
    {
        WebGpuSafeHandle.TrackAllocations = options.TrackAllocations;
        requiredFeatures ??= [];

        string[] enabledToggles = [.. options.EnabledToggles];
        string[] disabledToggles = [.. options.DisabledToggles];
        DawnInstanceOptions? dawnOptions = options.BackendValidation == DawnBackendValidationLevel.Disabled
            ? null
            : new DawnInstanceOptions(options.BackendValidation);
        var instance = (OperatingSystem.IsBrowser() ||
                        (enabledToggles.Length == 0 && disabledToggles.Length == 0 && dawnOptions is null)
                ? WebGPU.CreateInstance()
                : WebGPU.CreateInstance(new InstanceDescriptor
                {
                    EnabledToggles = enabledToggles,
                    DisabledToggles = disabledToggles,
                    DawnOptions = dawnOptions,
                }))
            ?? throw new GpuUnavailableException("Dawn could not create a WebGPU instance.");
        Adapter? adapter = null;
        GpuContext? context = null;
        try
        {
            // On Windows Dawn defaults to D3D12, but RequestAdapter(Undefined) still initializes the Vulkan loader and
            // scans all Vulkan layers before discarding them. Request D3D12 directly first and fall back to Undefined.
            if (options.Backend == BackendType.Undefined && OperatingSystem.IsWindows())
            {
                adapter = await instance.RequestAdapterAsync(new RequestAdapterOptions
                    {
                        BackendType = BackendType.D3D12,
                        PowerPreference = options.PowerPreference,
                        CompatibleSurface = null!,
                    })
                    .WaitAsync(options.StartupTimeout, cancellationToken);
            }

            adapter ??= await instance.RequestAdapterAsync(new RequestAdapterOptions
                {
                    BackendType = options.Backend,
                    PowerPreference = options.PowerPreference,
                    CompatibleSurface = null!,
                })
                .WaitAsync(options.StartupTimeout, cancellationToken)
                ?? throw new GpuUnavailableException($"No adapter is available for backend {options.Backend}.");

            context = new GpuContext(instance, adapter, logger, options);
            context.LogAdapter();

            var missing = requiredFeatures.Where(feature => !adapter.HasFeature(feature)).ToArray();
            if (missing.Length > 0)
                throw new GpuUnavailableException(
                    $"{context.AdapterInfo.Device} lacks required features: {string.Join(", ", missing)}.");

            var limits = adapter.GetLimits()
                ?? throw new GpuUnavailableException("The adapter did not report its limits.");
            FeatureName[] features =
            [
                .. requiredFeatures,
                .. options.OptionalFeatures.Where(feature =>
                    !requiredFeatures.Contains(feature) && adapter.HasFeature(feature)),
            ];
            context.Device = await adapter.RequestDeviceAsync(new DeviceDescriptor
                {
                    Label = "MainDevice",
                    RequiredFeatures = features,
                    RequiredLimits = limits,
                    DefaultQueue = new QueueDescriptor { Label = "MainQueue" },
                    EnabledToggles = enabledToggles,
                    DisabledToggles = disabledToggles,
                    BlobCache = OpenPipelineCache(options, logger),
                    DeviceLostCallback = context.OnDeviceLost,
                    UncapturedErrorCallback = context.OnUncapturedError,
                })
                .WaitAsync(options.StartupTimeout, cancellationToken);
            if (!OperatingSystem.IsBrowser())
                context.Device.SetLoggingCallback(context.OnDawnLog);
            return context;
        }
        catch
        {
            if (context is not null) context.Dispose();
            else
            {
                adapter?.Dispose();
                instance.Dispose();
            }

            throw;
        }
    }

    /// <summary>Destroys the device, which frees its GPU memory at once, then releases the device, adapter and instance.</summary>
    public void Dispose()
    {
        if (Device is { IsDisposed: false } device)
        {
            device.Destroy();
            device.Dispose();
        }

        Adapter.Dispose();
        Instance.Dispose();
    }

    private static PipelineCacheFolder? OpenPipelineCache(GpuOptions options, ILogger logger)
    {
        if (OperatingSystem.IsBrowser() || options.PipelineCacheFolder is not { Length: > 0 } folder) return null;
        try
        {
            var cache = new PipelineCacheFolder(folder, logger);
            cache.Trim(options.MaxPipelineCacheBytes);
            return cache;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "No pipeline cache in {Folder}; every start compiles all pipelines", folder);
            return null;
        }
    }

    private void LogAdapter()
    {
        _logger.LogInformation("GPU adapter {Device} ({Vendor}, {AdapterType}) on {Backend}, driver {Description}",
            AdapterInfo.Device, AdapterInfo.Vendor, AdapterInfo.AdapterType, AdapterInfo.BackendType,
            AdapterInfo.Description);

        var diagnostics = Adapter.GetDiagnostics();
        if (diagnostics.D3DShaderModel is { } shaderModel)
            _logger.LogInformation("GPU D3D shader model {Major}.{Minor}", shaderModel / 10, shaderModel % 10);
        if (diagnostics.VulkanDriverVersion is { } driverVersion)
            _logger.LogInformation("GPU Vulkan driver version 0x{DriverVersion:X8}", driverVersion);
        if (diagnostics.MemoryHeaps is { } heaps)
        {
            for (var index = 0; index < heaps.Count; index++)
            {
                var heap = heaps[index];
                _logger.LogInformation("GPU heap {Heap} has {Size} bytes ({Properties})", index, heap.Size, heap.Properties);
            }
        }

        ReadOnlySpan<TextureFormat> formats =
            [TextureFormat.BGRA8Unorm, TextureFormat.RGBA8Unorm, TextureFormat.RGB10A2Unorm, TextureFormat.RGBA16Float];
        foreach (var format in formats)
        {
            if (Adapter.GetFormatCapabilities(format) is not { } capabilities)
                continue;

            if (capabilities.DrmModifiers is { } modifiers)
                _logger.LogInformation("GPU format {Format} reports {DrmModifiers} DRM modifiers", format, modifiers.Count);
            else
                _logger.LogDebug("GPU format {Format} reports no platform-specific capability data", format);
        }
    }

    // Runs inside the WebGPU call that lost the device, so the stack trace and the debugger show that call. No WebGPU
    // calls in here: Dawn holds the device's lock.
    private void OnDeviceLost(DeviceLostReason reason, ReadOnlySpan<byte> message)
    {
        if (reason is DeviceLostReason.Destroyed or DeviceLostReason.CallbackCancelled)
        {
            _logger.LogDebug("GPU device released ({Reason})", reason);
            return;
        }

        Volatile.Write(ref _lost, 1);
        _logger.LogCritical("GPU device lost ({Reason}): {Message}\n{Usage}\nLost on thread {Thread}, in:\n{CallStack}",
            reason, Encoding.UTF8.GetString(message), GpuLossReport.DescribeUsage(),
            Thread.CurrentThread.Name ?? $"{Environment.CurrentManagedThreadId}", new StackTrace(true));

        if (Debugger.IsAttached)
        {
            if (_options.BreakOnGpuError) Debugger.Break();
        }
        else if (_options.LaunchDebuggerOnDeviceLoss)
        {
            Debugger.Launch();
        }
    }

    private void OnUncapturedError(ErrorType type, ReadOnlySpan<byte> message)
    {
        var text = Encoding.UTF8.GetString(message);
        switch (type)
        {
            case ErrorType.Validation:
                _logger.LogError("GPU validation error: {Message}", text);
                break;
            case ErrorType.OutOfMemory:
                _logger.LogCritical("GPU out of memory: {Message}", text);
                break;
            default:
                _logger.LogError("GPU {ErrorType} error: {Message}", type, text);
                break;
        }

        if (_options.BreakOnGpuError && Debugger.IsAttached)
            Debugger.Break();
    }

    private void OnDawnLog(LoggingType type, ReadOnlySpan<byte> message)
    {
        var level = type switch
        {
            LoggingType.Verbose => LogLevel.Debug,
            LoggingType.Info => LogLevel.Information,
            LoggingType.Warning => LogLevel.Warning,
            LoggingType.Error => LogLevel.Error,
            _ => LogLevel.Debug,
        };
        if (_logger.IsEnabled(level))
            _logger.Log(level, "Dawn: {Message}", Encoding.UTF8.GetString(message));
    }
}

/// <summary>The machine cannot provide the GPU the client needs.</summary>
public sealed class GpuUnavailableException(string message) : Exception(message);
