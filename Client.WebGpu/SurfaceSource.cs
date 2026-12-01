using WebGpuSharp;
using WebGpuSharp.FFI;

namespace Client.WebGpu;

/// <summary>
/// The window or canvas a surface presents to. Hosts supply a native window or a browser canvas selector; the
/// closed set makes <see cref="CreateSurface"/> fail to compile until a new platform case is handled.
/// </summary>
public closed record class SurfaceSource
{
    public sealed record class WindowsHwnd(nint Hinstance, nint Hwnd) : SurfaceSource;
    public sealed record class XlibWindow(nint Display, u64 Window) : SurfaceSource;
    public sealed record class WaylandSurface(nint Display, nint Surface) : SurfaceSource;
    public sealed record class MetalLayer(nint Layer) : SurfaceSource;
    public sealed record class AndroidNativeWindow(nint Window) : SurfaceSource;

    // TODO(verify): untested in a browser. The fork null-terminates the selector because emdawnwebgpu reads it as a
    // C string (WebGPUSharp 6ff4703, src/ffi/InstanceHandle.cs); confirm once the browser host exists.
    public sealed record class HtmlCanvas(string Selector) : SurfaceSource;

    /// <summary>Creates the surface. The handles must stay valid until the returned surface is disposed.</summary>
    internal Surface? CreateSurface(Instance instance, string label) => this switch
    {
        WindowsHwnd source => Create(instance, source, label),
        XlibWindow source => Create(instance, source, label),
        WaylandSurface source => Create(instance, source, label),
        MetalLayer source => Create(instance, source, label),
        AndroidNativeWindow source => Create(instance, source, label),
        HtmlCanvas source => Create(instance, source, label),
    };

    private static unsafe Surface? Create(Instance instance, WindowsHwnd source, string label)
    {
        var ffi = new SurfaceSourceWindowsHWNDFFI
        {
            Hinstance = (void*)source.Hinstance,
            Hwnd = (void*)source.Hwnd,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }

    private static unsafe Surface? Create(Instance instance, XlibWindow source, string label)
    {
        var ffi = new SurfaceSourceXlibWindowFFI
        {
            Display = (void*)source.Display,
            Window = source.Window,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }

    private static unsafe Surface? Create(Instance instance, WaylandSurface source, string label)
    {
        var ffi = new SurfaceSourceWaylandSurfaceFFI
        {
            Display = (void*)source.Display,
            Surface = (void*)source.Surface,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }

    private static unsafe Surface? Create(Instance instance, MetalLayer source, string label)
    {
        var ffi = new SurfaceSourceMetalLayerFFI
        {
            Layer = (void*)source.Layer,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }

    private static unsafe Surface? Create(Instance instance, AndroidNativeWindow source, string label)
    {
        var ffi = new SurfaceSourceAndroidNativeWindowFFI
        {
            Window = (void*)source.Window,
        };
        return instance.CreateSurface(new SurfaceDescriptor(ref ffi) { Label = label });
    }

    private static Surface? Create(Instance instance, HtmlCanvas source, string label) =>
        instance.CreateSurface(new SurfaceDescriptor(source.Selector) { Label = label });
}
