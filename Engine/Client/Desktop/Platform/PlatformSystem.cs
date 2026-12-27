using System.Runtime.InteropServices;
using Engine.Client.Core.Config;
using Engine.Client.WebGpu;
using Hexa.NET.SDL3;

namespace Engine.Client.Desktop.Platform;

public class PlatformSystem(ILogger<PlatformSystem> logger)
{
    public void Init()
    {
        SDL.SetHint(SDL.SDL_HINT_MOUSE_FOCUS_CLICKTHROUGH, "1");
        SDL.SetHint(SDL.SDL_HINT_FRAMEBUFFER_ACCELERATION, "1");
        SDL.Init(SDL.SDL_INIT_VIDEO | SDL.SDL_INIT_EVENTS);

        logger.LogInformation("PlatformSystem Init");
    }

    public void Shutdown()
    {
        logger.LogInformation("PlatformSystem Shutdown");
    }

    /// <summary>The native window behind <paramref name="window"/>, for creating its WebGPU surface.</summary>
    public static unsafe SurfaceSource CreateSurfaceSource(SDLWindowPtr window)
    {
        var props = SDL.GetWindowProperties(window);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var hwnd = (nint)SDL.GetPointerProperty(props, SDL.SDL_PROP_WINDOW_WIN32_HWND_POINTER, null);
            var hInstance = (nint)SDL.GetPointerProperty(props, SDL.SDL_PROP_WINDOW_WIN32_INSTANCE_POINTER, null);
            return new SurfaceSource.WindowsHwnd(hInstance, hwnd);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Create("BROWSER")))
        {
            return new SurfaceSource.HtmlCanvas("canvas");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var driverVersion = SDL.GetCurrentVideoDriverS();
            return driverVersion switch
            {
                "x11" => new SurfaceSource.XlibWindow(
                    (nint)SDL.GetPointerProperty(props, SDL.SDL_PROP_WINDOW_X11_DISPLAY_POINTER, null),
                    (u64)SDL.GetNumberProperty(props, SDL.SDL_PROP_WINDOW_X11_WINDOW_NUMBER, 0)),
                "wayland" => new SurfaceSource.WaylandSurface(
                    (nint)SDL.GetPointerProperty(props, SDL.SDL_PROP_WINDOW_WAYLAND_DISPLAY_POINTER, null),
                    (nint)SDL.GetPointerProperty(props, SDL.SDL_PROP_WINDOW_WAYLAND_SURFACE_POINTER, null)),
                _ => throw new PlatformNotSupportedException(
                    $"Your platform is not supported! {SDL.GetPlatformS()}, with video driver {driverVersion}")
            };
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // TODO(verify): Dawn needs a CAMetalLayer (SDL_Metal_CreateView + SDL_Metal_GetLayer); this passes the
            // UIKit window pointer the previous code used and has never run on macOS.
            return new SurfaceSource.MetalLayer(
                (nint)SDL.GetPointerProperty(props, SDL.SDL_PROP_WINDOW_UIKIT_WINDOW_POINTER, null));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Create("ANDROID")))
        {
            return new SurfaceSource.AndroidNativeWindow(
                (nint)SDL.GetPointerProperty(props, SDL.SDL_PROP_WINDOW_ANDROID_WINDOW_POINTER, null));
        }

        throw new PlatformNotSupportedException($"Your platform is not supported! {SDL.GetPlatformS()}");
    }
}