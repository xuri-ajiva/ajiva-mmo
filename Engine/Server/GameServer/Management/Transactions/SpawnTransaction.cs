using System.Diagnostics;
using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Server.Core.Rpc;
using Engine.Server.Core.Management.Transactions;

namespace Engine.Server.GameServer.Management.Transactions;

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
                    foreach (var entity in PrefabSpawner.Spawn(ecs, prefab, spawnPoint, Quaternion.Identity,
                                 ecs.GroupAt(spawnPoint)))
                    {
                        ecs.Place(entity);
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

        var (entry, prefab, _, _) = await PrefabAssets.LoadAsync(assets, Prefab, Revision, cancellationToken);
        _prefab = prefab;
        logger.LogInformation("Prepared spawn transaction {TransactionId}: prefab {Name}", Id, entry.Name);
    }
}
