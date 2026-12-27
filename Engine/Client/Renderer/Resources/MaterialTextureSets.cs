using System.Runtime.CompilerServices;
using WebGpuSharp;

namespace Engine.Client.Renderer.Resources;

/// <summary>
/// The five texture views of a material. Compared by reference: a texture gets another view when its mips change, and the
/// old one may be gone before all draws have let go of it.
/// </summary>
internal readonly record struct MaterialTextureViews(TextureView BaseColor, TextureView Normal,
    TextureView MetallicRoughness, TextureView Emissive, TextureView Occlusion)
{
    public bool Equals(MaterialTextureViews other) =>
        ReferenceEquals(BaseColor, other.BaseColor) && ReferenceEquals(Normal, other.Normal) &&
        ReferenceEquals(MetallicRoughness, other.MetallicRoughness) && ReferenceEquals(Emissive, other.Emissive) &&
        ReferenceEquals(Occlusion, other.Occlusion);

    public override i32 GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(BaseColor),
        RuntimeHelpers.GetHashCode(Normal), RuntimeHelpers.GetHashCode(MetallicRoughness),
        RuntimeHelpers.GetHashCode(Emissive), RuntimeHelpers.GetHashCode(Occlusion));
}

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
