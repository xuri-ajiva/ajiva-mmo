using System.Numerics;
using Client.Renderer;
using Client.Renderer.Renderers;
using Client.Renderer.Resources;
using Common.Assets;
using Hexa.NET.ImGui;
using WebGpuSharp;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// Shows one cooked texture with the colors it was stored with. Holds its GPU resource until <see cref="Clear"/>;
/// a texture the scene draws is shared, not uploaded again. Render thread only.
/// </summary>
internal sealed class TexturePreview(Scene scene, ResourceManager loader) : IDisposable
{
    private const f32 MaxHeight = 480;
    private const i32 AutomaticMip = -1;

    private CancellationTokenSource _cancel = new();
    private Task<AjivaTexture>? _load;

    /// <summary>The view shown: all mips, or <see cref="_mip"/> alone, in the display format.</summary>
    private TextureView? _view;

    private i32 _mip = AutomaticMip;

    /// <param name="entry">The texture. Another one is only shown after <see cref="Clear"/>.</param>
    public void Render(AssetEntry entry, TextureBlobHeader header)
    {
        if (scene.Assets is not { } assets) return;
        _load ??= assets.TextureAsync(entry, _cancel.Token);
        switch (_load)
        {
            case { IsFaulted: true }:
                ImGui.TextColored(new Vector4(.9f, .4f, .4f, 1), _load.Exception.GetBaseException().Message);
                return;
            case not { IsCompletedSuccessfully: true }:
                ImGui.TextDisabled("Uploading...");
                return;
        }

        var texture = _load.Result;
        if (_view is null)
            ShowMip(texture, header);

        ImGui.SetNextItemWidth(160);
        var label = _mip == AutomaticMip
            ? "automatic"
            : $"{_mip}: {TextureBlobHeader.MipWidth(header.Width, (u32)_mip)}x{TextureBlobHeader.MipHeight(header.Height, (u32)_mip)}";
        if (ImGui.SliderInt("Mip", ref _mip, AutomaticMip, (i32)header.MipCount - 1, label, ImGuiSliderFlags.AlwaysClamp))
            ShowMip(texture, header);

        var fit = Math.Min(Math.Max(ImGui.GetContentRegionAvail().X, 1) / header.Width, MaxHeight / header.Height);
        unsafe
        {
            // The grey behind it shows through where the texture is transparent.
            ImGui.ImageWithBg(new ImTextureRef(texId: _view!.ImGuiId),
                new Vector2(header.Width, header.Height) * fit, Vector2.Zero, Vector2.One, new Vector4(.35f, .35f, .35f, 1));
        }
    }

    private void ShowMip(AjivaTexture texture, TextureBlobHeader header)
    {
        _view?.Dispose();
        var allMips = _mip == AutomaticMip;
        _view = texture.Texture.CreateView(new TextureViewDescriptor
        {
            Label = allMips ? $"{texture.Name} - Preview" : $"{texture.Name} - Preview mip {_mip}",
            Format = CookedTexture.Formats(header.Format).Display,
            Dimension = TextureViewDimension.D2,
            Aspect = TextureAspect.All,
            BaseMipLevel = allMips ? 0 : (u32)_mip,
            MipLevelCount = allMips ? header.MipCount : 1,
            BaseArrayLayer = 0,
            ArrayLayerCount = 1,
        });
    }

    /// <summary>Lets go of the texture; its GPU memory is released unless something else uses it.</summary>
    public void Clear()
    {
        if (_load is not { } load) return;
        _load = null;
        _mip = AutomaticMip;
        _view?.Dispose();
        _view = null;
        _cancel.Cancel();
        _cancel.Dispose();
        _cancel = new CancellationTokenSource();

        var assets = scene.Assets!;
        load.ContinueWith(done =>
        {
            if (!done.IsCompletedSuccessfully)
            {
                _ = done.Exception;
                return;
            }

            done.Result.Dispose();
            loader.AfterFrame(assets.Trim);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public void Dispose()
    {
        Clear();
        _cancel.Dispose();
    }
}
