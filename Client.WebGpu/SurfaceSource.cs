using WebGpuSharp;
using WebGpuSharp.FFI;

namespace Client.WebGpu;

/// <summary>
/// The native window a surface presents to. Hosts build one from their windowing system (SDL on desktop); the
/// closed set makes <see cref="CreateSurface"/> fail to compile until a new platform case is handled.
/// </summary>
public closed record class SurfaceSource
{
    public sealed record class WindowsHwnd(nint Hinstance, nint Hwnd) : SurfaceSource;
    public sealed record class XlibWindow(nint Display, u64 Window) : SurfaceSource;
    public sealed record class WaylandSurface(nint Display, nint Surface) : SurfaceSource;
    public sealed record class MetalLayer(nint Layer) : SurfaceSource;
    public sealed record class AndroidNativeWindow(nint Window) : SurfaceSource;

    // TODO(WebGPUSharp fork): add an HtmlCanvas(string Selector) case for the browser host. Needs a wrapper for
    // EmscriptenSurfaceSourceCanvasHTMLSelector (SType 0x40000) and a SurfaceDescriptor constructor taking it.

    /// <summary>Creates the surface. The handles must stay valid until the returned surface is disposed.</summary>
    internal Surface? CreateSurface(Instance instance, string label) => this switch
    {
        WindowsHwnd source => Create(instance, source, label),
        XlibWindow source => Create(instance, source, label),
        WaylandSurface source => Create(instance, source, label),
        MetalLayer source => Create(instance, source, label),
        AndroidNativeWindow source => Create(instance, source, label),
    };

    // Each source struct starts with a ChainedStruct that Dawn reads by SType; WebGPUSharp leaves it unset.

    private static unsafe Surface? Create(Instance instance, WindowsHwnd source, string label)
    {
        var ffi = new SurfaceSourceWindowsHWNDFFI
        {
            Chain = new ChainedStruct { SType = SType.SurfaceSourceWindowsHWND },
            Hinstance = (void*)source.Hinstance,
            Hwnd = (void*)source.Hwnd,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }

    private static unsafe Surface? Create(Instance instance, XlibWindow source, string label)
    {
        var ffi = new SurfaceSourceXlibWindowFFI
        {
            Chain = new ChainedStruct { SType = SType.SurfaceSourceXlibWindow },
            Display = (void*)source.Display,
            Window = source.Window,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }

    private static unsafe Surface? Create(Instance instance, WaylandSurface source, string label)
    {
        var ffi = new SurfaceSourceWaylandSurfaceFFI
        {
            Chain = new ChainedStruct { SType = SType.SurfaceSourceWaylandSurface },
            Display = (void*)source.Display,
            Surface = (void*)source.Surface,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }

    private static unsafe Surface? Create(Instance instance, MetalLayer source, string label)
    {
        var ffi = new SurfaceSourceMetalLayerFFI
        {
            Chain = new ChainedStruct { SType = SType.SurfaceSourceMetalLayer },
            Layer = (void*)source.Layer,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }

    private static unsafe Surface? Create(Instance instance, AndroidNativeWindow source, string label)
    {
        var ffi = new SurfaceSourceAndroidNativeWindowFFI
        {
            Chain = new ChainedStruct { SType = SType.SurfaceSourceAndroidNativeWindow },
            Window = (void*)source.Window,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }
}
