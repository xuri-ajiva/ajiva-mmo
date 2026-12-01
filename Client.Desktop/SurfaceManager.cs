using Client.Desktop.Platform;
using Client.Renderer;
using Client.WebGpu.SilkBridge;
using Common;
using Hexa.NET.SDL3;
using Silk.NET.Maths;
using Silk.NET.WebGPU;
using Silk.NET.WebGPU.Safe;
using SurfaceConfiguration = Silk.NET.WebGPU.Safe.SurfaceConfiguration;

namespace Client.Desktop;

public class SurfaceManager(RendererApi api, ILogger<SurfaceManager> logger) : ISurfaceManager, IHostedService
{
    public TextureFormat DefaultSurfaceFormat => TextureFormat.Bgra8Unorm;
    public PresentMode DefaultPresentMode => PresentMode.Fifo;
    private readonly Dictionary<SDLWindowPtr, SurfaceInfo> _windowSurfaces = new();

    public SurfaceUsageInfoGuard GetWindowSurfaceTexture(SDLWindowPtr window)
    {
        var width = 0;
        var height = 0;
        SDL.GetWindowSizeInPixels(window, ref width, ref height);
        return GetSurfaceTexture(window, new Vector2D<u32>((u32)width, (u32)height));
    }

    public SurfaceUsageInfoGuard GetSurfaceTexture(SDLWindowPtr window, Vector2D<u32> requestedSize)
    {
        if (requestedSize.X == 0 || requestedSize.Y == 0) return default;

        if (!_windowSurfaces.TryGetValue(window, out var surface))
        {
            surface = new SurfaceInfo(PlatformSystem.CreateWebGpuSurface(window, api.Instance))
            {
                Format = DefaultSurfaceFormat,
                PresentMode = DefaultPresentMode
            };
            _windowSurfaces[window] = surface;
        }

        if (surface.Size != requestedSize || surface.RequestReConfigure)
        {
            ReconfigureSurface(surface, requestedSize);
        }

        unsafe
        {
            logger.LogTrace("Acquiring surface texture for window {Window} with size {Size}", (nint)window.Handle,
                requestedSize);
        }

        using var acquire = Instrumentation.NamedTrace("Acquiring Surface Texture");
        var frame = surface.Ptr.AcquireFrame(surface.Format, requestedSize.X, requestedSize.Y,
            out var status, out var suboptimal);
        surface.RequestReConfigure = suboptimal ||
                                     status is SurfaceGetCurrentTextureStatus.Outdated
                                         or SurfaceGetCurrentTextureStatus.Lost;
        switch (status)
        {
            case SurfaceGetCurrentTextureStatus.Success:
                return new SurfaceUsageInfoGuard(frame, surface, this);
            case SurfaceGetCurrentTextureStatus.Outdated:
            case SurfaceGetCurrentTextureStatus.Timeout:
                break;
            case SurfaceGetCurrentTextureStatus.Lost:
                logger.LogWarning("Surface lost");
                break;
            case SurfaceGetCurrentTextureStatus.OutOfMemory:
            case SurfaceGetCurrentTextureStatus.DeviceLost:
                logger.LogCritical("Surface acquisition failed with {Status}", status);
                break;
            default:
                logger.LogWarning("Unknown surface status: {Status}", status);
                break;
        }

        return default;
    }

    public void LogError(Exception exception, string message) => logger.LogError(exception, message);

    public void ReleaseWindowSurfaceTexture(SDLWindowPtr window)
    {
        if (_windowSurfaces.TryGetValue(window, out var surface))
        {
            surface.Ptr.Release();
            _windowSurfaces.Remove(window);
        }
    }

    private void ReconfigureSurface(SurfaceInfo surface, Vector2D<u32> requestedSize)
    {
        using var reconfigure = Instrumentation.NamedTrace("Reconfiguring Surface");
        surface.Size = requestedSize;
        surface.Ptr.Configure(new SurfaceConfiguration
        {
            AlphaMode = CompositeAlphaMode.Auto,
            Device = api.Device,
            Usage = TextureUsage.RenderAttachment,
            Format = surface.Format,
            ViewFormats = [surface.Format],
            Width = requestedSize.X,
            Height = requestedSize.Y,
            PresentMode = surface.PresentMode
        });
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        api.Poll();
        foreach (var surface in _windowSurfaces.Values)
        {
            surface.Ptr.Release();
        }

        _windowSurfaces.Clear();
        return Task.CompletedTask;
    }
}
