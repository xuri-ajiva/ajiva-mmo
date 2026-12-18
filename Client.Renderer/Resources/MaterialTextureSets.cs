using WebGpuSharp;

namespace Client.Renderer.Resources;

/// <summary>The five texture views of a material.</summary>
internal readonly record struct MaterialTextureViews(TextureView BaseColor, TextureView Normal,
    TextureView MetallicRoughness, TextureView Emissive, TextureView Occlusion);

/// <summary>A material's textures as one bind group, shared by every draw with the same five views.</summary>
internal sealed class MaterialTextureSet(MaterialTextureSets owner, MaterialTextureViews views, BindGroup bindGroup)
{
    public MaterialTextureSets Owner { get; } = owner;
    public MaterialTextureViews Views { get; } = views;
    public BindGroup BindGroup { get; } = bindGroup;
    internal i32 Users;

    public void Release() => Owner.Release(this);
}

/// <summary>
/// Makes one bind group per distinct set of material textures, so draws that share textures are drawn without binding
/// again. Counts its users: the last release retires the group. Render thread only.
/// </summary>
internal sealed class MaterialTextureSets(ResourceManager loader, Func<MaterialTextureViews, BindGroup> create) : IDisposable
{
    private readonly Dictionary<MaterialTextureViews, MaterialTextureSet> _sets = [];

    /// <summary>The set for <paramref name="views"/>; the caller releases it.</summary>
    public MaterialTextureSet Acquire(MaterialTextureViews views)
    {
        if (!_sets.TryGetValue(views, out var set)) _sets[views] = set = new MaterialTextureSet(this, views, create(views));
        set.Users++;
        return set;
    }

    internal void Release(MaterialTextureSet set)
    {
        if (--set.Users > 0 || !_sets.Remove(set.Views)) return;
        loader.Retire(set.BindGroup);
    }

    /// <summary>Retires every group; sets still held by draws are released into nothing.</summary>
    public void Dispose()
    {
        foreach (var set in _sets.Values) loader.Retire(set.BindGroup);
        _sets.Clear();
    }
}
