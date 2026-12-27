using System.Numerics;
using System.Text;
using Engine.Common.Core.Assets.Generation;
using Engine.Common.Core.Ecs;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>The entities a level starts with: its spawns, and the prefabs they are of.</summary>
/// <param name="Content">Names what is in it, so that a revision that changed something else can be told apart.</param>
/// <param name="Assets">The assets it was read from.</param>
/// <param name="Problems">Spawns that were left out, and why.</param>
public sealed record LevelEntities(IReadOnlyList<(LevelSpawn Spawn, PrefabData Prefab)> Spawns, IReadOnlySet<BlobHash> Content,
    IReadOnlySet<AssetId> Assets, IReadOnlyList<string> Problems)
{
    /// <summary>Those of a level and of all levels it streams.</summary>
    /// <param name="wanted">Takes the world bounds (min, max) of a level that is streamed by distance; null takes all.</param>
    /// <exception cref="AssetLoadException">The level can't be loaded.</exception>
    /// <exception cref="InvalidDataException">The asset isn't a level, or its logic blob is broken.</exception>
    public static async Task<LevelEntities> LoadAsync(IAssetSource assets, WorldRoot root,
        Func<Vector3, Vector3, bool>? wanted = null, CancellationToken token = default)
    {
        HashSet<BlobHash> content = [];
        HashSet<AssetId> read = [];
        List<(LevelSpawn, PrefabData)> spawns = [];
        List<string> problems = [];
        Dictionary<AssetId, PrefabData> prefabs = [];
        Queue<StreamedLevel> streamed = new(await LoadOneAsync(null));
        while (streamed.TryDequeue(out var next))
        {
            var (min, max) = next.WorldBounds;
            if (!next.IsAlwaysThere && wanted?.Invoke(min, max) == false) continue;
            try
            {
                foreach (var inner in await LoadOneAsync(next)) streamed.Enqueue(inner);
            }
            catch (Exception e) when (e is AssetLoadException or InvalidDataException)
            {
                problems.Add($"{next.Name}: {e.Message}");
            }
        }

        return new LevelEntities(spawns, content, read, problems);

        async Task<IReadOnlyList<StreamedLevel>> LoadOneAsync(StreamedLevel? place)
        {
            var id = place?.Level ?? root.Level;
            read.Add(id);
            var closure = await assets.LoadAsync(id, 0, AssetChannels.Logic, token: token);
            var level = closure.Assets.First(asset => asset.Id == id);
            if (level.Type is not (AssetType.Level or AssetType.Generator)) throw new InvalidDataException($"Asset {level.Name} ({id}) is not a level.");
            var logic = level.Blobs.FirstOrDefault(blob => (blob.Channel & AssetChannels.Logic) != 0);
            if (logic.Hash == default) return [];

            LevelLogicData data;
            if (level.Type == AssetType.Generator)
            {
                var generated = GeneratedLevel.Of(level, assets.Blobs, place?.Seed ?? root.Seed);
                content.Add(BlobHash.Compute(Encoding.UTF8.GetBytes(generated.Fingerprint())));
                data = generated.Logic();
            }
            else
            {
                content.Add(logic.Hash);
                data = PrefabAssets.Read<LevelLogicData>(assets, level, logic);
            }

            foreach (var spawn in data.Spawns)
                await AddSpawnAsync(place is null ? spawn : place.Placement.Place(spawn) with { Name = $"{place.Name}/{spawn.Name}" });
            return StreamedLevel.In(data.SubLevels, root, place);
        }

        async Task AddSpawnAsync(LevelSpawn spawn)
        {
            try
            {
                if (spawn.Prefab.IsEmpty)
                {
                    var single = new PrefabData([new PrefabEntity(-1, spawn.Components)]);
                    PrefabSpawner.Validate(single);
                    Add(spawn with { Components = [] }, single);
                    return;
                }

                if (!prefabs.TryGetValue(spawn.Prefab, out var prefab))
                {
                    read.Add(spawn.Prefab);
                    var loaded = await PrefabAssets.LoadAsync(assets, spawn.Prefab, 0, token);
                    read.UnionWith(loaded.Assets);
                    content.UnionWith(loaded.Content);
                    prefabs[spawn.Prefab] = prefab = loaded.Prefab;
                }

                Add(spawn, prefab);
            }
            catch (Exception e) when (e is AssetLoadException or InvalidDataException)
            {
                problems.Add($"{spawn.Name}: {e.Message}");
            }
        }

        void Add(LevelSpawn spawn, PrefabData prefab) => spawns.Add(spawn.CastShadows
            ? (spawn, prefab)
            : (spawn with { Components = PrefabComponent.WithoutShadows(spawn.Components) }, prefab.WithoutShadows()));
    }
}
