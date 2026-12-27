using Engine.Client.WebGpu;
using Hexa.NET.SDL3;
using WebGpuSharp;

namespace Engine.Client.Renderer;

/// <summary>
/// Owns one <see cref="GpuSurface"/> per SDL window. The surface is created on first use and released with
/// <see cref="ReleaseWindowSurface"/> before its window is destroyed. Render thread only.
/// </summary>
public interface ISurfaceManager
{
    /// <summary>
    /// The swapchain format of <paramref name="window"/>'s surface. Pipelines that draw to the window must use it.
    /// </summary>
    TextureFormat GetSurfaceFormat(SDLWindowPtr window);

    /// <summary>
    /// Acquires the window's next frame at its current pixel size. Returns false when nothing should be drawn this
    /// frame, for example while the window is minimized.
    /// </summary>
    bool TryAcquireFrame(SDLWindowPtr window, out SurfaceFrame frame);

    void ReleaseWindowSurface(SDLWindowPtr window);
}
