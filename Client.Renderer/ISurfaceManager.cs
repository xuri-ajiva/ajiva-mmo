using Common;
using Client.WebGpu.SilkBridge;
using Hexa.NET.SDL3;
using JetBrains.Annotations;
using Silk.NET.Maths;
using Silk.NET.WebGPU;
using Silk.NET.WebGPU.Safe;

namespace Client.Renderer;

public class SurfaceInfo(SurfacePtr ptr)
{
    public SurfacePtr Ptr { get; } = ptr;
    public Vector2D<u32> Size { get; set; }
    public bool RequestReConfigure { get; set; }
    public TextureFormat Format { get; set; }
    public PresentMode PresentMode { get; set; }
}

[MustDisposeResource]
public readonly ref struct SurfaceUsageInfoGuard : IDisposable
{
    private readonly SurfaceFrame _frame;
    private readonly SurfaceInfo _info;
    private readonly ISurfaceManager _manager;

    public SurfaceUsageInfoGuard([HandlesResourceDisposal] SurfaceFrame frame, SurfaceInfo info, ISurfaceManager manager)
    {
        _frame = frame;
        _info = info;
        _manager = manager;
    }

    public bool IsValid => _frame.IsValid;
    public TextureViewPtr TextureView => _frame.View;
    public Vector2D<u32> Size => new(_frame.Width, _frame.Height);

    public void Present()
    {
        if (!IsValid) return;
        try
        {
            using var present = Instrumentation.NamedTrace("Presenting");
            _frame.Present();
        }
        catch (Exception e)
        {
            _manager.LogError(e, "Error presenting surface");
            _info.RequestReConfigure = true;
        }
    }

    public void Dispose() => _frame.Dispose();
}

public interface ISurfaceManager
{
    TextureFormat DefaultSurfaceFormat { get; }
    PresentMode DefaultPresentMode { get; }
    SurfaceUsageInfoGuard GetWindowSurfaceTexture(SDLWindowPtr window);
    SurfaceUsageInfoGuard GetSurfaceTexture(SDLWindowPtr window, Vector2D<u32> requestedSize);
    void LogError(Exception exception, string message);
    void ReleaseWindowSurfaceTexture(SDLWindowPtr window);
}
