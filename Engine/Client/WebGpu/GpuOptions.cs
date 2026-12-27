using WebGpuSharp;

namespace Engine.Client.WebGpu;

/// <summary>The <c>Gpu</c> configuration section: how the client picks and drives its GPU.</summary>
public sealed record class GpuOptions
{
    public const string SectionName = "Gpu";

    /// <summary>
    /// The backend to request. <see cref="BackendType.Undefined"/> lets Dawn choose (D3D12 on Windows). Windows builds
    /// of Dawn also include Vulkan, so switching needs no other build.
    /// </summary>
    public BackendType Backend { get; init; } = BackendType.Undefined;

    public PowerPreference PowerPreference { get; init; } = PowerPreference.HighPerformance;

    /// <summary>
    /// Device features requested only when the adapter has them, for tools that work without (timestamp queries for
    /// the editor's GPU times). Callers check <see cref="Device.HasFeature"/> before using one.
    /// </summary>
    public IReadOnlyList<FeatureName> OptionalFeatures { get; init; } = [];

    /// <summary>Dawn toggle names to enable on the instance and device.</summary>
    public IReadOnlyList<string> EnabledToggles { get; init; } = [];

    /// <summary>Dawn toggle names to disable on the instance and device.</summary>
    public IReadOnlyList<string> DisabledToggles { get; init; } = [];

    /// <summary>Enables native Dawn backend validation through the instance shim. Ignored in browser builds.</summary>
    public DawnBackendValidationLevel BackendValidation { get; init; }

    /// <summary>Falls back to <see cref="PresentMode.Fifo"/>, which every surface supports, when unavailable.</summary>
    public PresentMode PresentMode { get; init; } = PresentMode.Fifo;

    /// <summary>Falls back to 8 bits where the surface lacks it, for example a browser canvas.</summary>
    public SurfaceColorDepth SurfaceColorDepth { get; init; } = SurfaceColorDepth.TenBit;

    /// <summary>
    /// Records where every WebGPU object was created, so leak reports name the allocation site. Costs a stack trace
    /// per object; meant for debug sessions.
    /// </summary>
    public bool TrackAllocations { get; init; }

    /// <summary>Breaks into an attached debugger on uncaptured GPU errors, at the call that caused them.</summary>
    public bool BreakOnGpuError { get; init; } = true;

    /// <summary>
    /// When the device is lost and no debugger is attached, offers to attach one, stopped inside the WebGPU call that
    /// lost it. The thread waits in the system's dialog until it is answered, so leave it off where nobody is watching.
    /// </summary>
    public bool LaunchDebuggerOnDeviceLoss { get; init; }

    /// <summary>
    /// Where compiled shaders and pipelines are kept between runs (<see cref="WebGpu.PipelineCacheFolder"/>). Without it
    /// every start compiles all of them, which takes seconds. Ignored in browser builds; the browser has its own cache.
    /// </summary>
    public string? PipelineCacheFolder { get; init; }

    /// <summary>How large <see cref="PipelineCacheFolder"/> may be at startup; the least recently used entries go first.</summary>
    public i64 MaxPipelineCacheBytes { get; init; } = 256L << 20;

    /// <summary>Upper bound for adapter and device requests at startup.</summary>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The <see cref="GpuUploadQueue"/>'s settings at startup; tools may change them while running.</summary>
    public UploadPacing UploadPacing { get; init; } = UploadPacing.FrameStage;

    /// <inheritdoc cref="GpuUploadQueue.MaxUploadsPerFrame"/>
    public i32 MaxUploadsPerFrame { get; init; }

    /// <inheritdoc cref="GpuUploadQueue.MaxBytesPerFrame"/>
    public u64 MaxUploadBytesPerFrame { get; init; }
}

/// <summary>
/// The swapchain's color depth. Pipelines that draw to the swapchain must use <see cref="GpuSurface.Format"/>,
/// never a hard-coded format.
/// </summary>
public enum SurfaceColorDepth
{
    /// <summary>BGRA8Unorm, or RGBA8Unorm.</summary>
    EightBit,

    /// <summary>RGB10A2Unorm: less banding in gradients. The 2-bit alpha does not matter for an opaque window.</summary>
    TenBit,

    // TODO: an Hdr case needs RGBA16Float, SurfaceColorManagement, and an HDR output transform in the renderer. Native
    // Dawn rejects SurfaceColorManagement (m155 and current main), so this works in the browser build only for now.
}
