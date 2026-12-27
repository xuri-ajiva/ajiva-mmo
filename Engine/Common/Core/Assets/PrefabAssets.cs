using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>A prefab that <see cref="PrefabSpawner"/> can spawn, with those it contains put in.</summary>
/// <param name="Content">The blobs it is from, which tell whether a revision changed it.</param>
/// <param name="Assets">The prefab itself and those in it.</param>
public sealed record LoadedPrefab(AssetEntry Entry, PrefabData Prefab, IReadOnlySet<BlobHash> Content, IReadOnlySet<AssetId> Assets);

/// <summary>Reads prefabs from an asset source.</summary>
public static class PrefabAssets
{
    /// <exception cref="AssetLoadException">The prefab or one of its blobs can't be loaded.</exception>
    /// <exception cref="InvalidDataException">The asset isn't a prefab this build can spawn, or contains one that isn't.</exception>
    public static async Task<LoadedPrefab> LoadAsync(IAssetSource assets, AssetId id, u64 revision, CancellationToken token = default)
    {
        // Has the prefabs in it too, all of the same revision and before those that contain them.
        var closure = await assets.LoadAsync(id, revision, AssetChannels.Logic | AssetChannels.Collision, token: token);
        var root = closure.Assets.FirstOrDefault(asset => asset.Id == id) ?? throw new InvalidDataException($"There is no asset {id}.");
        if (root.Type != AssetType.Prefab)
            throw new InvalidDataException($"Asset {root.Name} ({id}) is a {root.Type}, not a prefab.");

        HashSet<BlobHash> content = [];
        Dictionary<AssetId, PrefabData> prefabs = [];
        foreach (var entry in closure.Assets.Where(asset => asset.Type == AssetType.Prefab))
        {
            var blob = entry.Blobs.SingleOrDefault(blob => blob.Channel == AssetChannels.Logic);
            if (blob.Hash == default) throw new InvalidDataException($"Prefab {entry.Name} has no logic blob.");
            content.Add(blob.Hash);
            prefabs[entry.Id] = PrefabNesting.Flatten(Read<PrefabData>(assets, entry, blob), contained => prefabs.GetValueOrDefault(contained)
                ?? throw new InvalidDataException($"Prefab {entry.Name} contains {contained}, which is not a prefab it depends on."));
        }

        PrefabSpawner.Validate(prefabs[id]);
        return new LoadedPrefab(root, prefabs[id], content, prefabs.Keys.ToHashSet());
    }

    /// <summary>Reads a blob that is in the cache.</summary>
    internal static T Read<T>(IAssetSource assets, AssetEntry entry, AssetBlob blob) =>
        MemoryPackSerializer.Deserialize<T>(BlobContent.Read(assets.Blobs, blob))
        ?? throw new InvalidDataException($"{entry.Name} is empty.");
}
