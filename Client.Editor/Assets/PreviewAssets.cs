using System.Collections.Concurrent;
using System.Numerics;
using Client.Renderer.Resources;
using Client.Wgsl;
using Common.Assets;

namespace Client.Editor.Assets;

/// <summary>
/// What document previews read from cooked assets besides drawing them: the parts a model is made of, what a material
/// is, what is in a prefab, and how big a mesh is. Loads in the background; <see cref="Version"/> changes when something arrived, and what was there stays
/// until its replacement is. Use from the UI thread.
/// </summary>
public sealed class PreviewAssets(AssetResources assets, ILogger logger)
{
    private readonly ConcurrentDictionary<AssetId, Slot<StaticScene>> _models = [];
    private readonly ConcurrentDictionary<AssetId, Slot<MeshBounds>> _bounds = [];
    private readonly ConcurrentDictionary<AssetId, Slot<CookedMaterial>> _materials = [];
    private readonly ConcurrentDictionary<AssetId, Slot<PrefabData>> _prefabs = [];

    /// <summary>Of the cube that stands in for a missing mesh; the capsule is no bigger.</summary>
    private static readonly MeshBounds BuiltIn = new("Cube", new Vector3(-1), new Vector3(1));

    private i32 _version;

    /// <summary>Changes whenever something finished loading, successfully or not.</summary>
    public i32 Version => Volatile.Read(ref _version);

    /// <summary>The parts of a cooked model, or null while they load or if they can't be.</summary>
    /// <param name="model">Its level asset (<c>{key}/level</c>).</param>
    /// <param name="problem">Why it can't be loaded.</param>
    public StaticScene? Model(AssetId model, out string? problem)
    {
        var slot = Get(_models, model, LoadModelAsync);
        problem = slot.Problem;
        return slot.Value;
    }

    /// <summary>A cooked material, or null while it loads or if it can't be.</summary>
    /// <param name="problem">Why it can't be loaded.</param>
    public CookedMaterial? Material(AssetId material, out string? problem)
    {
        var slot = Get(_materials, material, LoadMaterialAsync);
        problem = slot.Problem;
        return slot.Value;
    }

    /// <summary>A cooked prefab, or null while it loads or if it can't be.</summary>
    /// <param name="problem">Why it can't be loaded.</param>
    public PrefabData? Prefab(AssetId prefab, out string? problem)
    {
        var slot = Get(_prefabs, prefab, LoadPrefabAsync);
        problem = slot.Problem;
        return slot.Value;
    }

    /// <summary>A mesh's name and the box around it in its own space, or null while they aren't known.</summary>
    public MeshBounds? Bounds(AssetId mesh) =>
        mesh.IsEmpty || mesh == BuiltInAssets.CapsuleMesh ? BuiltIn : Get(_bounds, mesh, LoadBoundsAsync).Value;

    /// <summary>What a level's bodies collide with. Meshes that aren't cooked, or not with collision, are left out.</summary>
    public async Task<LevelColliderSet> CollidersAsync(LevelCollisionData level, CancellationToken token)
    {
        var blobs = new ConcurrentDictionary<AssetId, u8[]>();
        await Task.WhenAll(level.Instances.Select(instance => instance.Mesh).Distinct().Select(async mesh =>
        {
            try
            {
                if (await LoadCollisionAsync(mesh, token) is { } blob) blobs[mesh] = blob;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                logger.LogInformation(e, "{Mesh} doesn't collide in the editor", mesh);
            }
        }));
        token.ThrowIfCancellationRequested();
        return LevelColliders.Build(level, mesh => blobs.GetValueOrDefault(mesh));
    }

    private async Task<u8[]?> LoadCollisionAsync(AssetId mesh, CancellationToken token)
    {
        var closure = await assets.Source.ResolveAsync(mesh, 0, AssetChannels.Collision, token);
        var blob = closure.Assets.First(asset => asset.Id == mesh).Blobs.FirstOrDefault(blob => blob.Channel == AssetChannels.Collision);
        if (blob.Hash == default) return null;
        await assets.Source.FetchAsync([blob.Hash], token);
        await using var stream = assets.Source.Blobs.OpenRead(blob.Hash)
                                 ?? throw new AssetLoadException($"Blob {blob.Hash} of {mesh} is not in the cache.");
        var bytes = new u8[blob.Size];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    /// <summary>Waits until nothing is loading, for tools without frames.</summary>
    public Task IdleAsync() => Task.WhenAll([.. _models.Values.Select(slot => slot.Load), .. _bounds.Values.Select(slot => slot.Load),
        .. _materials.Values.Select(slot => slot.Load), .. _prefabs.Values.Select(slot => slot.Load)]);

    /// <summary>Loads everything asked for so far again, for a new catalog revision.</summary>
    public void Refresh()
    {
        foreach (var (id, slot) in _models) Start(id, slot, LoadModelAsync);
        foreach (var (id, slot) in _bounds) Start(id, slot, LoadBoundsAsync);
        foreach (var (id, slot) in _materials) Start(id, slot, LoadMaterialAsync);
        foreach (var (id, slot) in _prefabs) Start(id, slot, LoadPrefabAsync);
    }

    private Slot<T> Get<T>(ConcurrentDictionary<AssetId, Slot<T>> slots, AssetId id, Func<AssetId, Task<T>> load)
        where T : class
    {
        if (slots.TryGetValue(id, out var slot)) return slot;
        slots[id] = slot = new Slot<T>();
        Start(id, slot, load);
        return slot;
    }

    private void Start<T>(AssetId id, Slot<T> slot, Func<AssetId, Task<T>> load) where T : class
    {
        var attempt = ++slot.Attempt;
        slot.Load = Task.Run(async () =>
        {
            T? value = null;
            string? problem = null;
            try
            {
                value = await load(id);
            }
            catch (Exception e)
            {
                problem = e.Message;
                logger.LogInformation(e, "The editor can't preview {Asset}", id);
            }

            lock (slot)
            {
                if (slot.Attempt != attempt) return; // a newer revision is on its way
                if (value is not null) slot.Value = value;
                slot.Problem = problem;
            }

            Interlocked.Increment(ref _version);
        });
    }

    private async Task<StaticScene> LoadModelAsync(AssetId id)
    {
        var entry = await ResolveAsync(id, AssetType.Level);
        await assets.Source.FetchAsync(entry.Blobs.Where(AssetResources.IsRenderBlob).Select(blob => blob.Hash));
        return assets.Level(entry).Geometry;
    }

    private async Task<CookedMaterial> LoadMaterialAsync(AssetId id)
    {
        var entry = await ResolveAsync(id, AssetType.Material);
        await assets.Source.FetchAsync(entry.Blobs.Where(AssetResources.IsRenderBlob).Select(blob => blob.Hash));
        return new CookedMaterial(entry.Name, assets.Material(entry));
    }

    private async Task<PrefabData> LoadPrefabAsync(AssetId id) => (await PrefabAssets.LoadAsync(assets.Source, id, 0)).Prefab;

    private async Task<MeshBounds> LoadBoundsAsync(AssetId id)
    {
        var entry = await ResolveAsync(id, AssetType.Mesh);
        var blob = entry.Blobs.First(blob => (blob.Channel & AssetChannels.Render) != 0 && blob.Variant == SceneVertex.Layout.Hash);
        await assets.Source.FetchAsync([blob.Hash]);
        await using var stream = assets.Source.Blobs.OpenRead(blob.Hash)
                                 ?? throw new AssetLoadException($"Blob {blob.Hash} of {entry.Name} is not in the cache.");
        var header = new u8[MeshBlobHeader.Size];
        await stream.ReadExactlyAsync(header);
        var mesh = MeshBlobHeader.Read(header, blob.Size);
        return new MeshBounds(entry.Name, mesh.BoundsMin, mesh.BoundsMax);
    }

    private async Task<AssetEntry> ResolveAsync(AssetId id, AssetType expected)
    {
        var closure = await assets.Source.ResolveAsync(id, 0, AssetChannels.Render);
        var entry = closure.Assets.First(asset => asset.Id == id);
        return entry.Type == expected ? entry : throw new InvalidDataException($"{entry.Name} is a {entry.Type}, not a {expected}.");
    }

    private sealed class Slot<T> where T : class
    {
        public volatile T? Value;
        public volatile string? Problem;
        public volatile i32 Attempt;

        /// <summary>The latest attempt; never fails.</summary>
        public Task Load = Task.CompletedTask;
    }
}

public sealed record CookedMaterial(string Name, MaterialData Data);

public sealed record MeshBounds(string Name, Vector3 Min, Vector3 Max);
