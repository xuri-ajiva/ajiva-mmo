using Engine.Client.Renderer.Resources;
using WebGpuSharp;

namespace Engine.Client.Renderer.Pipelines;

/// <summary>
/// A texture of ever smaller levels, filled on the GPU, for an image of a given size. Level 0 has half the image's size.
/// </summary>
internal sealed class LevelTexture(ResourceManager loader, string label, TextureUsage usage, i32 mostLevels,
    TextureFormat format = LevelTexture.Format) : IDisposable
{
    public const TextureFormat Format = TextureFormat.RGBA16Float;

    private Texture? _texture;
    private TextureView? _view;
    private TextureView[] _levels = [];
    private (u32 Width, u32 Height) _size;

    public Texture Texture => _texture ?? throw NoSize();

    /// <summary>All levels, to sample between them.</summary>
    public TextureView View => _view ?? throw NoSize();

    /// <summary>Each level on its own.</summary>
    public ReadOnlySpan<TextureView> Levels => _levels;

    public (u32 Width, u32 Height) SizeOf(i32 level) =>
        (Math.Max(_size.Width >> (level + 1), 1), Math.Max(_size.Height >> (level + 1), 1));

    /// <summary>Returns whether the views are new, so that bind groups with the old ones must go.</summary>
    /// <param name="width">Of the image, not of level 0.</param>
    public bool EnsureSize(u32 width, u32 height)
    {
        if (_size == (width, height)) return false;
        Release();
        _size = (width, height);
        var (w, h) = SizeOf(0);
        var count = Math.Min(mostLevels, (i32)u32.Log2(Math.Min(w, h)) + 1);
        _texture = loader.Gpu.Device.CreateTexture(new TextureDescriptor
        {
            Label = label,
            Usage = usage | TextureUsage.TextureBinding,
            Dimension = TextureDimension.D2,
            Size = new Extent3D(w, h, 1),
            Format = format,
            MipLevelCount = (u32)count,
            SampleCount = 1,
        });
        _view = _texture.CreateView();
        _levels = new TextureView[count];
        for (var i = 0; i < count; i++)
            _levels[i] = _texture.CreateView(new TextureViewDescriptor
            {
                Label = $"{label} Level {i}",
                Format = format,
                Dimension = TextureViewDimension.D2,
                Aspect = TextureAspect.All,
                BaseMipLevel = (u32)i,
                MipLevelCount = 1,
                BaseArrayLayer = 0,
                ArrayLayerCount = 1,
            });
        return true;
    }

    private InvalidOperationException NoSize() => new($"{label} has no size yet.");

    private void Release()
    {
        foreach (var level in _levels) loader.Retire(level);
        if (_view is not null) loader.Retire(_view);
        if (_texture is not null) loader.Retire(_texture);
        (_levels, _view, _texture) = ([], null, null);
    }

    public void Dispose() => Release();
}
