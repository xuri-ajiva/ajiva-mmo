using System.Diagnostics;
using System.Numerics;
using Common.Assets;
using Common.Ecs;
using MemoryPack;
using Server.Common.Rpc;
using Server.Common.Management.Transactions;

namespace Server.Management.Transactions;

/// <summary>Spawns a prefab from the catalog on a grid over the worker's part of an area.</summary>
/// <param name="assets">Where prefabs come from; null when the worker has no asset server configured.</param>
public class SpawnTransaction(ILogger<SpawnTransaction> logger, NServerEcs ecs, IAssetSource? assets)
    : IServerTransaction
{
    private PrefabData? _prefab;

    public TransactionId Id { get; init; }

    public required AssetId Prefab;
    public required u64 Revision;
    public required Vector3 MinBounds;
    public required Vector3 MaxBounds;
    public required f32 Spacing;

    public void Execute(u64 currentTick)
    {
        var prefab = _prefab ?? throw new UnreachableException(
            $"Spawn transaction {Id} executes without a prefab; it is only executed after it was prepared.");
        var worldWrapper = new GameWorldWrapper(ecs);

        var count = 0;
        ecs.DoLocked(() =>
        {
            // todo optimize with spatial partitioning and actual region we own
            // Region intersections use an exclusive maximum. Including it spawns
            // a duplicate border row in the neighboring server's chunks.
            for (float x = MinBounds.X; x < MaxBounds.X; x += Spacing)
            {
                for (float z = MinBounds.Z; z < MaxBounds.Z; z += Spacing)
                {
                    var spawnPoint = new Vector3(x, MinBounds.Y, z);
                    foreach (var entity in PrefabSpawner.Spawn(worldWrapper, prefab, spawnPoint,
                                 Quaternion.Identity, EcsSide.Server))
                    {
                        var position = ecs.Position.Get(entity);
                        var chunkCoord = ecs.Grid.GetChunkCoord(position.Value, position.Level);
                        var spatialChunk = ecs.Grid.GetChunkData(chunkCoord);
                        ecs.Spacial.Add(entity,
                            new SpacialData { CurrentChunk = chunkCoord, PreviousChunk = chunkCoord });
                        spatialChunk.Add(entity);
                        spatialChunk.MarkDirty();
                        count++;
                    }
                }
            }
        });

        logger.LogInformation("Spawned {EntityCount} entities of prefab {Prefab} for transaction {TransactionId} at tick {Tick}",
            count, Prefab, Id, currentTick);
    }

    /// <exception cref="AssetLoadException">The prefab or one of its blobs can't be loaded.</exception>
    /// <exception cref="InvalidDataException">The asset isn't a prefab this build can spawn.</exception>
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        if (assets is null)
            throw new InvalidOperationException("This worker has no asset server configured (Assets:Address).");

        var closure = await assets.LoadAsync(Prefab, Revision, AssetChannels.Logic | AssetChannels.Collision,
            token: cancellationToken);
        var entry = closure.Assets.First(asset => asset.Id == Prefab);
        if (entry.Type != AssetType.Prefab)
            throw new InvalidDataException($"Asset {entry.Name} ({Prefab}) is a {entry.Type}, not a prefab.");
        var blob = entry.Blobs.SingleOrDefault(blob => blob.Channel == AssetChannels.Logic);
        if (blob.Hash == default)
            throw new InvalidDataException($"Prefab {entry.Name} has no logic blob.");

        u8[] bytes;
        await using (var stream = assets.Blobs.OpenRead(blob.Hash)
                                  ?? throw new AssetLoadException($"Blob {blob.Hash} is not in the cache."))
        {
            bytes = new u8[blob.Size];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
        }

        var prefab = MemoryPackSerializer.Deserialize<PrefabData>(bytes)
                     ?? throw new InvalidDataException($"Prefab {entry.Name} is empty.");
        PrefabSpawner.Validate(prefab);
        _prefab = prefab;
        logger.LogInformation("Prepared spawn transaction {TransactionId}: prefab {Name} at revision {Revision}",
            Id, entry.Name, closure.Revision);
    }
}
