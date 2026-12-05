using System.Diagnostics;
using System.Numerics;
using Common.Assets;
using Common.Ecs;
using Server.Common.Rpc;
using Server.Common.Management.Transactions;

namespace Server.Management.Transactions;

public class SpawnTransaction(ILogger<SpawnTransaction> logger, NServerEcs ecs) : IServerTransaction
{
    public TransactionId Id { get; init; }

    public void Execute(u64 currentTick)
    {
        if (!AssetRegistry.Prefabs.TryGetValue(Prefab, out var prefab))
        {
            logger.LogWarning("Prefab {PrefabId} not found for transaction {TransactionId}", Prefab, Id);
            // how did we arrive here?
            throw new UnreachableException(
                "Prefab not found for spawn transaction, it should be present once we said ready");
        }

        var worldWrapper = new GameWorldWrapper(ecs);

        logger.LogInformation("Spawn transaction {TransactionId}", Id);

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
                    foreach (var entity in PrefabSpawner.Spawn(worldWrapper, prefab.Data, spawnPoint,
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

        logger.LogInformation("Spawned {EntityCount} entities of prefab {PrefabId}", count, Prefab);
        logger.LogInformation("Executed spawn transaction {TransactionId} at tick {Tick}", Id, currentTick);
    }

    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        if (!AssetRegistry.Prefabs.TryGetValue(Prefab, out var prefab))
            throw new InvalidOperationException($"Prefab {Prefab} is not known to this worker.");
        PrefabSpawner.Validate(prefab.Data);

        // TODO Load asset to ensure it's available
        // assetSystem.LoadPrefabsRecursively(root: prefabId);
        await Task.Delay(Random.Shared.Next(200, 1000), cancellationToken); // Simulate some loading time
        logger.LogInformation("Prepared spawn transaction {TransactionId} for prefab {PrefabId}", Id, Prefab);
    }

    public required PrefabId Prefab;
    public required Vector3 MinBounds;
    public required Vector3 MaxBounds;
    public required f32 Spacing;
}
