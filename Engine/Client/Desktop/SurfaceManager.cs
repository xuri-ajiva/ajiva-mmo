using Engine.Client.Desktop.Platform;
using Engine.Client.Renderer;
using Engine.Client.WebGpu;
using Engine.Common.Core;
using Hexa.NET.SDL3;
using WebGpuSharp;

namespace Engine.Client.Desktop;

/// <summary>
/// Maps SDL windows to <see cref="GpuSurface"/>s. Constructed before the GPU exists (it is a hosted service), so the
/// context is taken from <see cref="GpuContextHost"/> when the first surface is created.
/// </summary>
public sealed class SurfaceManager(GpuContextHost gpuHost, GpuOptions options, ILogger<GpuSurface> surfaceLogger)
    : ISurfaceManager, IHostedService
{
    private readonly Dictionary<SDLWindowPtr, GpuSurface> _surfaces = new();

    public TextureFormat GetSurfaceFormat(SDLWindowPtr window) => GetOrCreateSurface(window).Format;

    public bool TryAcquireFrame(SDLWindowPtr window, out SurfaceFrame frame)
    {
        var width = 0;
        var height = 0;
        SDL.GetWindowSizeInPixels(window, ref width, ref height);

        var surface = GetOrCreateSurface(window);
        using var acquire = Instrumentation.NamedTrace("Acquiring Surface Texture");
        return surface.TryAcquireFrame((u32)Math.Max(width, 0), (u32)Math.Max(height, 0), out frame);
    }

    public void ReleaseWindowSurface(SDLWindowPtr window)
    {
        if (_surfaces.Remove(window, out var surface))
            surface.Dispose();
    }

    private unsafe GpuSurface GetOrCreateSurface(SDLWindowPtr window)
    {
        if (_surfaces.TryGetValue(window, out var surface)) return surface;

        surface = new GpuSurface(gpuHost.Context, PlatformSystem.CreateSurfaceSource(window), options, surfaceLogger,
            $"Window 0x{(nint)window.Handle:X}");
        _surfaces[window] = surface;
        return surface;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var surface in _surfaces.Values)
        {
            surface.Dispose();
        }

        _surfaces.Clear();
        return Task.CompletedTask;
    }
}
