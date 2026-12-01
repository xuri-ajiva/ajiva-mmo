using System.Runtime.CompilerServices;
using Silk.NET.WebGPU;
using Silk.NET.WebGPU.Safe;

namespace Client.Renderer.VirtualFramebuffers;

public class VirtualFramebuffer : IDisposable
{
    internal struct ColorTarget(string name, TextureFormat format, TexturePtr? tex, TextureViewPtr? view)
    {
        public readonly string Name = name;
        public readonly TextureFormat Format = format;
        public TexturePtr? Tex = tex;
        public TextureViewPtr? View = view;
    }

    internal struct DepthStencilTarget(
        TextureFormat format,
        TexturePtr? tex,
        TextureViewPtr? view,
        TextureViewPtr? depthOnlyView)
    {
        public readonly TextureFormat Format = format;
        public TexturePtr? Tex = tex;
        public TextureViewPtr? View = view;
        public TextureViewPtr? DepthOnlyView = depthOnlyView;
    }

    public record struct ColorTargetView(TexturePtr Tex, TextureViewPtr View);

    public record struct DepthStencilTargetView(TexturePtr Tex, TextureViewPtr View, TextureViewPtr DepthOnlyView);

    private readonly string? _label;
    private readonly DevicePtr _device;

    public TextureFormat? DepthStencilFormat => _hasDepthStencil ? _depthStencil.Format : null;
    public TextureFormat GetFormat(i32 index) => _colorTargets[index].Format;

    private readonly ColorTarget[] _colorTargets;
    private readonly bool _hasDepthStencil;
    private DepthStencilTarget _depthStencil;

    public u32 Width { get; private set; }
    public u32 Height { get; private set; }

    public VirtualFramebuffer(DevicePtr device,
        (string name, TextureFormat format)[] colorTargets, TextureFormat? depthStencilFormat,
        u32 width = 0, u32 height = 0, string? label = null)
    {
        _label = label;
        _device = device;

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

        colorTarget = new ColorTargetView(
            _colorTargets[index].Tex.GetValueOrDefault(),
            _colorTargets[index].View.GetValueOrDefault()
        );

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

        depthTarget = new DepthStencilTargetView(
            _depthStencil.Tex.GetValueOrDefault(),
            _depthStencil.View.GetValueOrDefault(),
            _depthStencil.DepthOnlyView.GetValueOrDefault()
        );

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

        for (var i = 0; i < _colorTargets.Length; i++)
        {
            ref var target = ref _colorTargets[i];
            target.Tex = _device.CreateTexture(usageFlags, TextureDimension.Dimension2D,
                new Extent3D(width, height, 1),
                target.Format, 1, 1, new ReadOnlySpan<TextureFormat>(in target.Format),
                label: _label == null ? null : $"{_label}:{target.Name}");

            target.View = target.Tex?.CreateView(target.Format, TextureViewDimension.Dimension2D,
                TextureAspect.All, 0, 1, 0, 1,
                label: _label == null ? null : $"{_label}:{target.Name}_View");
        }


        if (!_hasDepthStencil) return;

        ref var depthTarget = ref _depthStencil;
        depthTarget.Tex = _device.CreateTexture(usageFlags, TextureDimension.Dimension2D,
            new Extent3D(width, height, 1),
            depthTarget.Format, 1, 1, new ReadOnlySpan<TextureFormat>(in depthTarget.Format),
            label: _label == null ? null : $"{_label}:DepthStencil");

        depthTarget.View = depthTarget.Tex?.CreateView(depthTarget.Format,
            TextureViewDimension.Dimension2D,
            TextureAspect.All, 0, 1, 0, 1,
            label: _label == null ? null : $"{_label}:DepthStencil_View");

        depthTarget.DepthOnlyView = depthTarget.Tex?.CreateView(depthTarget.Format,
            TextureViewDimension.Dimension2D,
            TextureAspect.DepthOnly, 0, 1, 0, 1,
            label: _label == null ? null : $"{_label}:DepthStencil_View(Depth)");
    }

    public void Release()
    {
        foreach (ref var target in _colorTargets.AsSpan())
        {
            target.View?.Release();
            target.View = null;
            target.Tex?.Destroy();
            target.Tex?.Release();
            target.Tex = null;
        }

        _depthStencil.View?.Release();
        _depthStencil.View = null;
        _depthStencil.DepthOnlyView?.Release();
        _depthStencil.DepthOnlyView = null;
        _depthStencil.Tex?.Destroy();
        _depthStencil.Tex?.Release();
        _depthStencil.Tex = null;
        Width = 0;
        Height = 0;
    }

    public void Dispose()
    {
        Release();
    }
}
