using WebGpuSharp;

namespace Engine.Client.WebGpu;

/// <summary>Dawn-only device features that WebGPUSharp's generated <see cref="FeatureName"/> does not list.</summary>
public static class DawnFeatures
{
    /// <summary>
    /// Makes every call on the device and its children take a device-wide lock, so native Dawn can be used from
    /// several threads (asset loaders writing buffers and textures while the render thread records). Without it,
    /// native Dawn is single-threaded. Browsers don't have it and don't need it.
    /// </summary>
    /// <remarks><c>WGPUFeatureName_ImplicitDeviceSynchronization</c> in Dawn's <c>webgpu.h</c>.</remarks>
    public const FeatureName ImplicitDeviceSynchronization = (FeatureName)0x0005_0004;

    /// <summary>The features the client needs on this platform for multi-threaded use of one device.</summary>
    public static IReadOnlyList<FeatureName> ForMultiThreadedDevice =>
        OperatingSystem.IsBrowser() ? [] : [ImplicitDeviceSynchronization];
}
