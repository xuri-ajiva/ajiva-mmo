using JetBrains.Annotations;
using WebGpuSharp;

namespace Engine.Client.WebGpu;

/// <summary>
/// A window's swapchain: picks a format and present mode once, reconfigures on resize or when the platform reports
/// the surface outdated, and hands out one <see cref="SurfaceFrame"/> per rendered frame. Use it from the render
/// thread only.
/// </summary>
public sealed class GpuSurface : IDisposable
{
    private readonly GpuContext _context;
    private readonly ILogger _logger;
    private readonly string _label;
    private readonly TextureUsage _usage;
    private bool _configured;
    private bool _reconfigure = true;
    private SurfaceGetCurrentTextureStatus? _reportedFailure;

    /// <param name="usage">
    /// How frames are written. Add <see cref="TextureUsage.CopyDst"/> to copy a finished image into them instead of
    /// rendering.
    /// </param>
    public GpuSurface(GpuContext context, SurfaceSource source, GpuOptions options, ILogger<GpuSurface> logger,
        string label = "Surface", TextureUsage usage = TextureUsage.RenderAttachment)
    {
        _context = context;
        _logger = logger;
        _label = label;
        _usage = usage;
        Surface = source.CreateSurface(context.Instance, label)
            ?? throw new GpuUnavailableException($"Dawn could not create surface '{label}' from {source}.");
        try
        {
            var capabilities = Surface.GetCapabilities(context.Adapter)
                ?? throw new GpuUnavailableException($"Surface '{label}' reported no capabilities.");
            Format = ChooseFormat(capabilities.Formats, options.SurfaceColorDepth);
            PresentMode = ChoosePresentMode(capabilities.PresentModes, options.PresentMode);
        }
        catch
        {
            Surface.Dispose();
            throw;
        }

        _logger.LogDebug("Surface {Label} uses {Format} with {PresentMode}", label, Format, PresentMode);
    }

    public Surface Surface { get; }
    public TextureFormat Format { get; }
    public PresentMode PresentMode { get; }
    public u32 Width { get; private set; }
    public u32 Height { get; private set; }

    /// <summary>
    /// Acquires the next frame at the window's current pixel size. Returns false when there is nothing to draw this
    /// frame: a minimized window, a timeout, or a surface that has to be reconfigured first (done for the next call).
    /// </summary>
    public bool TryAcquireFrame(u32 width, u32 height, out SurfaceFrame frame)
    {
        frame = default;
        if (width == 0 || height == 0) return false;
        if (_reconfigure || width != Width || height != Height) Configure(width, height);

        var current = Surface.GetCurrentTexture();
        var outcome = Classify(current.Status);
        if (outcome is AcquireOutcome.Render or AcquireOutcome.RenderThenReconfigure && current.Texture is { } texture)
        {
            _reconfigure = outcome == AcquireOutcome.RenderThenReconfigure;
            _reportedFailure = null;
            TextureView view;
            try
            {
                view = texture.CreateView();
            }
            catch
            {
                texture.Dispose();
                throw;
            }

            frame = new SurfaceFrame(this, texture, view);
            return true;
        }

        current.Texture?.Dispose();
        _reconfigure |= outcome is AcquireOutcome.SkipAndReconfigure;
        ReportSkippedFrame(current.Status, outcome);
        return false;
    }

    /// <summary>Unconfigures and releases the surface. The window it was created from must still exist.</summary>
    public void Dispose()
    {
        if (_configured) Surface.Unconfigure();
        Surface.Dispose();
    }

    private void Configure(u32 width, u32 height)
    {
        Surface.Configure(new SurfaceConfiguration
        {
            Device = _context.Device,
            Format = Format,
            Usage = _usage,
            AlphaMode = CompositeAlphaMode.Auto,
            Width = width,
            Height = height,
            PresentMode = PresentMode,
        });
        _configured = true;
        _reconfigure = false;
        Width = width;
        Height = height;
    }

    // A broken surface fails every frame, so each failure state is logged once until a frame renders again.
    private void ReportSkippedFrame(SurfaceGetCurrentTextureStatus status, AcquireOutcome outcome)
    {
        if (_reportedFailure == status) return;
        _reportedFailure = status;
        if (outcome == AcquireOutcome.Fail)
            _logger.LogError("Surface {Label} cannot provide frames: {Status}", _label, status);
        else
            _logger.LogDebug("Surface {Label} skipped a frame: {Status}", _label, status);
    }

    /// <summary>
    /// All candidates are non-sRGB (UNORM) formats, so the renderer's output encoding is the same whichever is picked.
    /// Respects the surface's preferred 8-bit format order (first entry in <paramref name="supported"/>).
    /// </summary>
    internal static TextureFormat ChooseFormat(ReadOnlySpan<TextureFormat> supported, SurfaceColorDepth depth)
    {
        if (supported.IsEmpty) throw new GpuUnavailableException("The surface supports no texture formats.");
        if (depth == SurfaceColorDepth.TenBit && supported.Contains(TextureFormat.RGB10A2Unorm))
            return TextureFormat.RGB10A2Unorm;
        foreach (var format in supported)
            if (format is TextureFormat.BGRA8Unorm or TextureFormat.RGBA8Unorm)
                return format;
        return supported[0];
    }

    internal static PresentMode ChoosePresentMode(ReadOnlySpan<PresentMode> supported, PresentMode requested) =>
        supported.Contains(requested) ? requested : PresentMode.Fifo;

    internal static AcquireOutcome Classify(SurfaceGetCurrentTextureStatus status) => status switch
    {
        SurfaceGetCurrentTextureStatus.SuccessOptimal => AcquireOutcome.Render,
        SurfaceGetCurrentTextureStatus.SuccessSuboptimal => AcquireOutcome.RenderThenReconfigure,
        SurfaceGetCurrentTextureStatus.Timeout => AcquireOutcome.Skip,
        SurfaceGetCurrentTextureStatus.Outdated or SurfaceGetCurrentTextureStatus.Lost => AcquireOutcome.SkipAndReconfigure,
        _ => AcquireOutcome.Fail,
    };

    internal enum AcquireOutcome
    {
        Render,
        RenderThenReconfigure,
        Skip,
        SkipAndReconfigure,
        Fail,
    }
}

/// <summary>
/// One acquired swapchain image. Render into <see cref="View"/>, call <see cref="Present"/> after the frame's
/// commands are submitted, and dispose it before acquiring the next one.
/// </summary>
[MustDisposeResource]
public readonly ref struct SurfaceFrame : IDisposable
{
    private readonly GpuSurface _surface;

    internal SurfaceFrame(GpuSurface surface, Texture texture, TextureView view)
    {
        _surface = surface;
        Texture = texture;
        View = view;
    }

    public Texture Texture { get; }
    public TextureView View { get; }
    public u32 Width => _surface.Width;
    public u32 Height => _surface.Height;
    public TextureFormat Format => _surface.Format;

    /// <summary>
    /// Presents on native surfaces. A browser canvas presents by itself when control returns to the event loop, and
    /// emdawnwebgpu aborts on <c>wgpuSurfacePresent</c>, so this does nothing there.
    /// </summary>
    public void Present()
    {
        if (!OperatingSystem.IsBrowser()) _surface.Surface.Present();
    }

    public void Dispose()
    {
        View?.Dispose();
        Texture?.Dispose();
    }
}
