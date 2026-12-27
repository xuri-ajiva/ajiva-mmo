using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// One cooked blob of an asset. An asset has a blob per consumer (a mesh has a render blob and a collision blob) and
/// may have several variants of one.
/// </summary>
/// <param name="Variant">
/// Which variant this is, 0 when there is only one. Its meaning depends on the asset type: a mesh's vertex layout
/// hash, or which mip of a texture.
/// </param>
/// <param name="Hash">Of the bytes as stored.</param>
/// <param name="Size">Bytes as stored and transferred.</param>
/// <param name="UnpackedSize">Bytes of what is packed in it, or 0 if it is stored as it is. See <see cref="BlobContent"/>.</param>
[MemoryPackable]
public readonly partial record struct AssetBlob(AssetChannels Channel, u64 Variant, BlobHash Hash, u64 Size, u64 UnpackedSize = 0)
{
    [MemoryPackIgnore] public bool IsPacked => UnpackedSize != 0;
    [MemoryPackIgnore] public u64 ContentSize => IsPacked ? UnpackedSize : Size;
}

/// <summary>An asset another asset needs, and for which channels it needs it.</summary>
[MemoryPackable]
public readonly partial record struct AssetDependency(AssetId Id, AssetChannels Channels);

/// <summary>An asset in one catalog revision: its blobs and the assets it depends on.</summary>
/// <param name="Name">A readable path for tools and logs, for example <c>sponza/materials/brick</c>. Not unique.</param>
[MemoryPackable]
public sealed partial record AssetEntry(
    AssetId Id,
    AssetType Type,
    string Name,
    IReadOnlyList<AssetBlob> Blobs,
    IReadOnlyList<AssetDependency> Dependencies)
{
    /// <summary>Whether a consumer gets the same from both entries. The name doesn't count: it is only for readers.</summary>
    public bool HasSameContent(AssetEntry other) =>
        Id == other.Id && Type == other.Type && Blobs.SequenceEqual(other.Blobs) &&
        Dependencies.SequenceEqual(other.Dependencies);

    /// <summary>This entry with only the blobs and dependencies that <paramref name="channels"/> need.</summary>
    public AssetEntry Filter(AssetChannels channels) => this with
    {
        Blobs = [.. Blobs.Where(blob => (blob.Channel & channels) != 0)],
        Dependencies = [.. Dependencies.Where(dependency => (dependency.Channels & channels) != 0)],
    };
}
