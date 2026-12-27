using System.Runtime.CompilerServices;
using Engine.Client.Renderer.Resources;
using WebGpuSharp;

namespace Engine.Client.Renderer.VirtualFramebuffers;

/// <summary>
/// A set of render targets of one size. Resizing replaces the textures; the old ones are retired to the end of the
/// frame, because the frame being recorded (or ImGui showing a target) may still reference them.
/// </summary>
public class VirtualFramebuffer : IDisposable
{
    internal struct ColorTarget(string name, TextureFormat format, Texture? tex, TextureView? view)
    {
        public readonly string Name = name;
        public readonly TextureFormat Format = format;
        public Texture? Tex = tex;
        public TextureView? View = view;
    }

    internal struct DepthStencilTarget(
        TextureFormat format,
        Texture? tex,
        TextureView? view,
        TextureView? depthOnlyView)
    {
        public readonly TextureFormat Format = format;
        public Texture? Tex = tex;
        public TextureView? View = view;
        public TextureView? DepthOnlyView = depthOnlyView;
    }

    public record struct ColorTargetView(Texture Tex, TextureView View);

    public record struct DepthStencilTargetView(Texture Tex, TextureView View, TextureView DepthOnlyView);

    private readonly string? _label;
    private readonly ResourceManager _loader;

    public TextureFormat? DepthStencilFormat => _hasDepthStencil ? _depthStencil.Format : null;
    public TextureFormat GetFormat(i32 index) => _colorTargets[index].Format;

    private readonly ColorTarget[] _colorTargets;
    private readonly bool _hasDepthStencil;
    private DepthStencilTarget _depthStencil;

    public u32 Width { get; private set; }
    public u32 Height { get; private set; }

    public VirtualFramebuffer(ResourceManager loader,
        (string name, TextureFormat format)[] colorTargets, TextureFormat? depthStencilFormat,
        u32 width = 0, u32 height = 0, string? label = null)
    {
        _label = label;
        _loader = loader;

        _colorTargets = Array.ConvertAll(colorTargets,
            x => new ColorTarget(x.name, x.format, null, null)
        );

        if (depthStencilFormat is { } format)
        {
            _hasDepthStencil = true;
            _depthStencil = new DepthStencilTarget(format, null, null, null);
        }

        EnsureSize(width, height);
    }

    public bool HasViews => Width != 0 && Height != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetColorTarget(i32 index, out ColorTargetView colorTarget)
    {
        if (!HasViews)
        {
            colorTarget = default;
            return false;
        }

        colorTarget = new ColorTargetView(_colorTargets[index].Tex!, _colorTargets[index].View!);

        return true;
    }

    public bool TryGetDepthTarget(out DepthStencilTargetView? depthTarget)
    {
        if (!HasViews)
        {
            depthTarget = null;
            return false;
        }

        if (!_hasDepthStencil)
        {
            depthTarget = null;
            return true;
        }

        depthTarget = new DepthStencilTargetView(_depthStencil.Tex!, _depthStencil.View!, _depthStencil.DepthOnlyView!);

        return true;
    }

    public void EnsureSize(u32 width, u32 height)
    {
        if (width == Width && height == Height)
            return;

        Release();
        if (width == 0 || height == 0) return;

        try
        {
            CreateTargets(width, height);
            Width = width;
            Height = height;
        }
        catch
        {
            Release();
            throw;
        }
    }

    private void CreateTargets(u32 width, u32 height)
    {
        const TextureUsage usageFlags = TextureUsage.RenderAttachment | TextureUsage.TextureBinding;
        // CopySrc lets a host without a UI layer copy a finished color target straight into its surface.
        const TextureUsage colorUsageFlags = usageFlags | TextureUsage.CopySrc;
        var device = _loader.Gpu.Device;

        for (var i = 0; i < _colorTargets.Length; i++)
        {
            ref var target = ref _colorTargets[i];
            target.Tex = CreateTexture(device, target.Format, width, height, colorUsageFlags,
                _label == null ? null : $"{_label}:{target.Name}");
            target.View = CreateView(target.Tex, target.Format, TextureAspect.All,
                _label == null ? null : $"{_label}:{target.Name}_View");
        }

        if (!_hasDepthStencil) return;

        ref var depthTarget = ref _depthStencil;
        var depthUsageFlags = depthTarget.Format == TextureFormat.Depth32Float
            ? usageFlags | TextureUsage.CopySrc
            : usageFlags;
        depthTarget.Tex = CreateTexture(device, depthTarget.Format, width, height, depthUsageFlags,
            _label == null ? null : $"{_label}:DepthStencil");
        depthTarget.View = CreateView(depthTarget.Tex, depthTarget.Format, TextureAspect.All,
            _label == null ? null : $"{_label}:DepthStencil_View");
        depthTarget.DepthOnlyView = CreateView(depthTarget.Tex, depthTarget.Format, TextureAspect.DepthOnly,
            _label == null ? null : $"{_label}:DepthStencil_View(Depth)");
    }

    private static Texture CreateTexture(Device device, TextureFormat format, u32 width, u32 height,
        TextureUsage usage, string? label) =>
        device.CreateTexture(new TextureDescriptor
        {
            Label = label,
            Usage = usage,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(width, height, 1),
            Format = format,
            MipLevelCount = 1,
            SampleCount = 1,
        });

    private static TextureView CreateView(Texture texture, TextureFormat format, TextureAspect aspect,
        string? label) =>
        texture.CreateView(new TextureViewDescriptor
        {
            Label = label,
            Format = format,
            Dimension = TextureViewDimension.D2,
            Aspect = aspect,
            BaseMipLevel = 0,
            MipLevelCount = 1,
            BaseArrayLayer = 0,
            ArrayLayerCount = 1,
        });

    public void Release()
    {
        foreach (ref var target in _colorTargets.AsSpan())
        {
            RetireView(ref target.View);
            RetireTexture(ref target.Tex);
        }

        RetireView(ref _depthStencil.View);
        RetireView(ref _depthStencil.DepthOnlyView);
        RetireTexture(ref _depthStencil.Tex);
        Width = 0;
        Height = 0;
    }

    private void RetireView(ref TextureView? view)
    {
        if (view is not null) _loader.Retire(view);
        view = null;
    }

    private void RetireTexture(ref Texture? texture)
    {
        if (texture is not null) _loader.Retire(texture);
        texture = null;
    }

    public void Dispose()
    {
        Release();
    }
}
