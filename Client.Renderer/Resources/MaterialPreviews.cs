using System.Diagnostics.CodeAnalysis;
using Common.Assets;

namespace Client.Renderer.Resources;

/// <summary>
/// Materials that a tool is working on, which entities show in place of the catalog's in every world. The asset
/// itself needn't be in the catalog; a texture that isn't is left out. Use from the render thread only.
/// </summary>
public sealed class MaterialPreviews
{
    private readonly Dictionary<AssetId, MaterialData> _materials = [];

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

    /// <summary>Goes back to what the catalog has.</summary>
    public void Hide(AssetId material)
    {
        if (_materials.Remove(material)) Version++;
    }
}
