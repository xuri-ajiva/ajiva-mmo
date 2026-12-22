using System.Numerics;
using Common.Ecs;
using MemoryPack;

namespace Common.Assets;

/// <summary>The entities a level starts with: its spawns, and the prefabs they are of.</summary>
/// <param name="Content">Names what is in it, so that a revision that changed something else can be told apart.</param>
/// <param name="Assets">The assets it was read from.</param>
/// <param name="Problems">Spawns that were left out, and why.</param>
public sealed record LevelEntities(IReadOnlyList<(LevelSpawn Spawn, PrefabData Prefab)> Spawns, IReadOnlySet<BlobHash> Content,
    IReadOnlySet<AssetId> Assets, IReadOnlyList<string> Problems)
{
    /// <exception cref="AssetLoadException">The level can't be loaded.</exception>
    /// <exception cref="InvalidDataException">The asset isn't a level, or its logic blob is broken.</exception>
    public static async Task<LevelEntities> LoadAsync(IAssetSource assets, string levelName, CancellationToken token = default)
    {
        var root = LevelColliders.LevelAssetId(levelName);
        var closure = await assets.LoadAsync(root, 0, AssetChannels.Logic, token: token);
        var level = closure.Assets.First(asset => asset.Id == root);
        if (level.Type != AssetType.Level) throw new InvalidDataException($"Asset {levelName} ({root}) is not a level.");

        HashSet<BlobHash> content = [];
        HashSet<AssetId> read = [root];
        List<(LevelSpawn, PrefabData)> spawns = [];
        List<string> problems = [];
        var logic = level.Blobs.FirstOrDefault(blob => (blob.Channel & AssetChannels.Logic) != 0);
        if (logic.Hash == default) return new LevelEntities(spawns, content, read, problems);

        content.Add(logic.Hash);
        var data = await PrefabAssets.ReadAsync<LevelLogicData>(assets, level, logic, token);
        Dictionary<AssetId, PrefabData> prefabs = [];
        foreach (var spawn in data.Spawns)
        {
            try
            {
                if (spawn.Prefab.IsEmpty)
                {
                    var single = new PrefabData([new PrefabEntity(-1, spawn.Components)]);
                    PrefabSpawner.Validate(single);
                    Add(spawn with { Components = [] }, single);
                    continue;
                }

                if (!prefabs.TryGetValue(spawn.Prefab, out var prefab))
                {
                    read.Add(spawn.Prefab);
                    var (entry, blob, loaded) = await PrefabAssets.LoadAsync(assets, spawn.Prefab, 0, token);
                    content.Add(blob);
                    prefabs[entry.Id] = prefab = loaded;
                }

                Add(spawn, prefab);
            }
            catch (Exception e) when (e is AssetLoadException or InvalidDataException)
            {
                problems.Add($"{spawn.Name}: {e.Message}");
            }
        }

        return new LevelEntities(spawns, content, read, problems);

        void Add(LevelSpawn spawn, PrefabData prefab) => spawns.Add(spawn.CastShadows
            ? (spawn, prefab)
            : (spawn with { Components = PrefabComponent.WithoutShadows(spawn.Components) }, prefab.WithoutShadows()));
    }
}
