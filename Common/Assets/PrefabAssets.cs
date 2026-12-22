using MemoryPack;

namespace Common.Assets;

/// <summary>Reads prefabs from an asset source.</summary>
public static class PrefabAssets
{
    /// <returns>A prefab that <see cref="PrefabSpawner"/> can spawn, and the blob it is from.</returns>
    /// <exception cref="AssetLoadException">The prefab or its blob can't be loaded.</exception>
    /// <exception cref="InvalidDataException">The asset isn't a prefab this build can spawn.</exception>
    public static async Task<(AssetEntry Entry, BlobHash Blob, PrefabData Prefab)> LoadAsync(IAssetSource assets, AssetId id, u64 revision,
        CancellationToken token = default)
    {
        var closure = await assets.LoadAsync(id, revision, AssetChannels.Logic | AssetChannels.Collision, token: token);
        var entry = closure.Assets.First(asset => asset.Id == id);
        if (entry.Type != AssetType.Prefab)
            throw new InvalidDataException($"Asset {entry.Name} ({id}) is a {entry.Type}, not a prefab.");
        var blob = entry.Blobs.SingleOrDefault(blob => blob.Channel == AssetChannels.Logic);
        if (blob.Hash == default)
            throw new InvalidDataException($"Prefab {entry.Name} has no logic blob.");
        var prefab = Read<PrefabData>(assets, entry, blob);
        PrefabSpawner.Validate(prefab);
        return (entry, blob.Hash, prefab);
    }

    /// <summary>Reads a blob that is in the cache.</summary>
    internal static T Read<T>(IAssetSource assets, AssetEntry entry, AssetBlob blob) =>
        MemoryPackSerializer.Deserialize<T>(BlobContent.Read(assets.Blobs, blob))
        ?? throw new InvalidDataException($"{entry.Name} is empty.");
}
