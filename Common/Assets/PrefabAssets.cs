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
        var prefab = await ReadAsync<PrefabData>(assets, entry, blob, token);
        PrefabSpawner.Validate(prefab);
        return (entry, blob.Hash, prefab);
    }

    /// <summary>Reads a blob that is in the cache.</summary>
    internal static async Task<T> ReadAsync<T>(IAssetSource assets, AssetEntry entry, AssetBlob blob, CancellationToken token)
    {
        await using var stream = assets.Blobs.OpenRead(blob.Hash)
                                 ?? throw new AssetLoadException($"Blob {blob.Hash} of {entry.Name} is not in the cache.");
        var bytes = new u8[blob.Size];
        await stream.ReadExactlyAsync(bytes, token);
        return MemoryPackSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException($"{entry.Name} is empty.");
    }
}
