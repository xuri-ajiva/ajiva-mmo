using System.Diagnostics.CodeAnalysis;
using Engine.Common.Core.Assets;

namespace Engine.Client.Renderer.Resources;

/// <summary>
/// Materials that a tool is working on, which entities show in place of the catalog's in every world. The asset
/// itself needn't be in the catalog, nor its textures if they are shown here too; others that aren't are left out. Use
/// from the render thread only.
/// </summary>
public sealed class MaterialPreviews
{
    private readonly Dictionary<AssetId, MaterialData> _materials = [];
    private readonly Dictionary<AssetId, AssetEntry> _textures = [];

    /// <summary>Changes whenever a preview does.</summary>
    public u64 Version { get; private set; }

    public bool TryGet(AssetId material, [NotNullWhen(true)] out MaterialData? data) =>
        _materials.TryGetValue(material, out data);

    public void Show(AssetId material, MaterialData data)
    {
        if (_materials.TryGetValue(material, out var shown) && shown == data) return;
        _materials[material] = data;
        Version++;
    }

    /// <summary>What previewed materials show of a texture in place of the catalog's, or null.</summary>
    public AssetEntry? Texture(AssetId texture) => _textures.GetValueOrDefault(texture);

    /// <param name="texture">Its render blob must be in the store of the <see cref="AssetResources.Source"/>.</param>
    public void ShowTexture(AssetEntry texture)
    {
        _textures[texture.Id] = texture;
        Version++;
    }

    public void HideTexture(AssetId texture)
    {
        if (_textures.Remove(texture)) Version++;
    }

    /// <summary>Goes back to what the catalog has.</summary>
    public void Hide(AssetId material)
    {
        if (_materials.Remove(material)) Version++;
    }
}
