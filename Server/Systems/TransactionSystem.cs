using System.Numerics;
using Common.Networking.Rpc;
using Common.Systems;
using Server.Core;
using Server.Management.Transactions;
using Server.Common.Core;
using Server.Common.Management.Transactions;
using Server.Common.Rpc;
using Common.Assets;

namespace Server.Systems;

/// <summary>
/// Runs transactions that several workers execute on the same tick; today only spawns requested through
/// <see cref="IWorkerSpawn"/>.
/// </summary>
/// <remarks>
/// <see cref="IWorkerSpawn"/> calls arrive from <see cref="ManagementSystem.Tick"/> on the tick thread under the
/// world lock, and <see cref="Tick"/> runs on the same thread, so <see cref="_pending"/> needs no lock. Only
/// <see cref="IServerTransaction.PrepareAsync"/> runs elsewhere; its result is picked up in <see cref="Tick"/>.
/// </remarks>
public class TransactionSystem(
    NServerEcs world,
    ILogger<TransactionSystem> logger,
    IServiceProvider provider,
    GameServerInstanceConfig config,
    ServerMetrics metrics)
    : IServerSystem, IWorkerSpawn, IAsyncDisposable
{
    /// <summary>Ticks between finishing the preparation and the earliest tick this worker offers to execute at.</summary>
    private const u64 ReadyMargin = 10;

    private readonly Dictionary<TransactionId, PendingTransaction> _pending = new();

    internal sealed class PendingTransaction(IServerTransaction transaction, ISpawnCoordinator coordinator)
    {
        public IServerTransaction Transaction { get; } = transaction;
        public ISpawnCoordinator Coordinator { get; } = coordinator;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Preparation { get; set; } = Task.CompletedTask;
        public u64? ReadyTick { get; set; }
        public u64? ExecuteTick { get; set; }
    }

    public void Prepare(TransactionId transaction, PrefabId prefab, Vector3 min, Vector3 max, f32 spacing)
    {
        var coordinator = this.GetProxy<ISpawnCoordinator>(); // back to the tool that asked
        if (_pending.ContainsKey(transaction))
        {
            logger.LogWarning("Transaction {TransactionId} is already pending; ignoring the second Prepare", transaction);
            return;
        }

        logger.LogDebug("Preparing spawn transaction {TransactionId} for prefab {PrefabId}", transaction, prefab);
        var spawn = new SpawnTransaction(provider.GetRequiredService<ILogger<SpawnTransaction>>(), world)
        {
            Id = transaction,
            Prefab = prefab,
            MinBounds = min,
            MaxBounds = max,
            Spacing = spacing,
        };
        var pending = new PendingTransaction(spawn, coordinator);
        pending.Preparation = Task.Run(() => spawn.PrepareAsync(pending.Cancellation.Token));
        _pending[transaction] = pending;
    }

    public void Execute(TransactionId transaction, u64 tick)
    {
        if (_pending.TryGetValue(transaction, out var pending))
            pending.ExecuteTick = tick;
        else
            logger.LogWarning("Execute for unknown transaction {TransactionId}", transaction);
    }

    public void Abort(TransactionId transaction)
    {
        if (!_pending.Remove(transaction, out var pending)) return;
        pending.Cancellation.Cancel();
        pending.Cancellation.Dispose();
        metrics.Transaction(TransactionOutcome.Aborted);
        logger.LogInformation("Aborted transaction {TransactionId}", transaction);
    }

    public void Tick(UpdateInfo info)
    {
        var tick = info.Ticks;
        List<TransactionId>? done = null;
        foreach (var (id, pending) in _pending)
        {
            if (pending.ReadyTick is not { } readyTick)
            {
                if (!pending.Preparation.IsCompleted) continue;
                if (!ReportPrepared(pending, tick, out readyTick))
                {
                    (done ??= []).Add(id);
                    continue;
                }
            }

            if (pending.ExecuteTick is not { } executeTick || tick < Math.Max(executeTick, readyTick))
                continue;

            if (tick > executeTick)
                logger.LogWarning("Transaction {TransactionId} executes at tick {Tick}, {Late} ticks after the agreed tick",
                    id, tick, tick - executeTick);
            pending.Transaction.Execute(tick);
            metrics.TransactionExecuted(tick - executeTick);
            logger.LogInformation("Completed transaction {TransactionId} at tick {Tick}", id, tick);
            (done ??= []).Add(id);
        }

        if (done is null) return;
        foreach (var id in done)
        {
            if (_pending.Remove(id, out var pending))
                pending.Cancellation.Dispose();
        }
    }

    /// <summary>
    /// Tells the coordinator how the finished preparation went. Returns <c>false</c> if the transaction is over:
    /// the preparation failed, or the coordinator can't be reached any more, so no <c>Execute</c> will come.
    /// </summary>
    private bool ReportPrepared(PendingTransaction pending, u64 tick, out u64 readyTick)
    {
        var id = pending.Transaction.Id;
        var preparation = pending.Preparation;
        readyTick = tick + ReadyMargin;
        try
        {
            if (preparation.IsCompletedSuccessfully)
            {
                pending.Coordinator.Prepared(id, config.Id, readyTick);
                pending.ReadyTick = readyTick;
                metrics.Transaction(TransactionOutcome.Prepared);
                return true;
            }

            var error = preparation.Exception?.GetBaseException();
            var reason = error?.Message ?? "preparation was cancelled";
            logger.LogWarning(error, "Transaction {TransactionId} failed to prepare", id);
            pending.Coordinator.Failed(id, config.Id, reason);
            metrics.Transaction(TransactionOutcome.Failed);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogWarning(e, "Coordinator of transaction {TransactionId} is gone; dropping it", id);
            metrics.Transaction(TransactionOutcome.Dropped);
        }

        return false;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var pending in _pending.Values)
        {
            pending.Cancellation.Cancel();
            pending.Cancellation.Dispose();
        }

        _pending.Clear();
        return ValueTask.CompletedTask;
    }

    // TODO(cluster): receivers of the old worker <-> worker entity packets (BulkEntityTransfer, UpdateEntity,
    // BulkDeleteEntity). Nothing sent them. Port them once border proxies or migration are designed; they assumed
    // the caller does not hold the world lock.
    //
    // public void TransferEntities(ServerId originalServer, CoreEntityData[] entities)
    // {
    //     world.DoLocked(() =>
    //     {
    //         foreach (var entityData in entities)
    //         {
    //             var newId = world.CreateEntity();
    //             world.Position[newId] = new Position { Value = entityData.Transform.Position };
    //             world.Rotation[newId] = new Rotation { Value = entityData.Transform.Rotation };
    //             world.Scale[newId] = new Scale { Value = entityData.Transform.Scale };
    //             world.Velocity[newId] = entityData.Velocity;
    //             world.EntityType[newId] = new EntityType { TypeId = entityData.EntityTypeId };
    //             world.NetState[newId] = new NetState
    //                 { Id = new NetEntId(originalServer, entityData.EntityId), CreatedTick = _currentTick };
    //         }
    //     });
    // }
    //
    // public void UpdateEntity(NetEntId netId, Vector3? pos, Quaternion? rot, Vector3? vel)
    // {
    //     world.DoLocked(() =>
    //     {
    //         foreach (var (id, state) in world.NetState)
    //         {
    //             if (state.Id == netId)
    //             {
    //                 if (pos.HasValue) world.Position[id] = new Position { Value = pos.Value };
    //                 if (rot.HasValue) world.Rotation[id] = new Rotation { Value = rot.Value };
    //                 if (vel.HasValue) world.Velocity[id] = new Velocity { }; // bug: drops the sent velocity
    //                 break;
    //             }
    //         }
    //     });
    // }
    //
    // public void DeleteEntities(NetEntId[] entityIds)
    // {
    //     var idsToDelete = new HashSet<NetEntId>(entityIds);
    //     world.DoLocked(() =>
    //     {
    //         var toDelete = new List<EntityId>();
    //         foreach (var (id, state) in world.NetState)
    //         {
    //             if (idsToDelete.Contains(state.Id))
    //                 toDelete.Add(id);
    //         }
    //
    //         foreach (var id in toDelete)
    //             world.DeleteEntity(id);
    //     });
    // }
}
