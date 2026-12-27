using System.Diagnostics;
using System.Numerics;
using Engine.Common.Core;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Systems;
using Engine.Server.GameServer;
using Engine.Server.GameServer.Management;
using Engine.Server.GameServer.Management.Transactions;
using Engine.Server.Core;
using Engine.Server.Core.Management.Transactions;
using Engine.Server.Core.Rpc;
using Engine.Common.Core.Assets;

namespace Engine.Server.GameServer.Systems;

/// <summary>
/// Runs transactions that several workers execute on the same tick; today only spawns requested through
/// <see cref="IWorkerSpawn"/>. Its edits of single entities (<see cref="LiveEntityEdits"/>) happen as they arrive.
/// </summary>
/// <remarks>
/// <see cref="IWorkerSpawn"/> calls arrive from <see cref="ManagementSystem.Tick"/> on the tick thread under the
/// world lock, and <see cref="Tick"/> runs on the same thread, so <see cref="_pending"/> needs no lock. Only
/// <see cref="IServerTransaction.PrepareAsync"/> runs elsewhere; its result is picked up in <see cref="Tick"/>.
/// A traced <see cref="Prepare"/> or <see cref="Execute"/> keeps its trace, so the later steps join it.
/// </remarks>
public class TransactionSystem(
    NServerEcs world,
    ILogger<TransactionSystem> logger,
    IServiceProvider provider,
    GameServerInstanceConfig config,
    ServerMetrics metrics,
    Instrumentation instrumentation)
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

        /// <summary>The span of the last traced call for this transaction; <c>default</c> if it isn't traced.</summary>
        public ActivityContext Trace { get; set; }
    }

    public void Prepare(TransactionId transaction, AssetId prefab, u64 revision, Vector3 min, Vector3 max, f32 spacing)
    {
        var coordinator = this.GetProxy<ISpawnCoordinator>(); // back to the tool that asked
        if (_pending.ContainsKey(transaction))
        {
            logger.LogWarning("Transaction {TransactionId} is already pending; ignoring the second Prepare", transaction);
            return;
        }

        logger.LogDebug("Preparing spawn transaction {TransactionId} for prefab {Prefab} at revision {Revision}",
            transaction, prefab, revision);
        var spawn = new SpawnTransaction(provider.GetRequiredService<ILogger<SpawnTransaction>>(), world,
            provider.GetService<IAssetSource>())
        {
            Id = transaction,
            Prefab = prefab,
            Revision = revision,
            MinBounds = min,
            MaxBounds = max,
            Spacing = spacing,
        };
        var pending = new PendingTransaction(spawn, coordinator) { Trace = Activity.Current?.Context ?? default };
        pending.Preparation = Task.Run(async () =>
        {
            using var trace = pending.Trace == default
                ? null
                : instrumentation.ActivitySource.StartActivity("spawn prepare", ActivityKind.Internal, pending.Trace);
            await spawn.PrepareAsync(pending.Cancellation.Token);
        });
        _pending[transaction] = pending;
    }

    public void Execute(TransactionId transaction, u64 tick)
    {
        if (_pending.TryGetValue(transaction, out var pending))
        {
            pending.ExecuteTick = tick;
            if (Activity.Current is { } call)
                pending.Trace = call.Context;
        }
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

    public void SetComponent(EntityId entity, ComponentTypeId component, ReadOnlySpan<u8> data) =>
        LogRefused(entity, component, LiveEntityEdits.Set(world, entity, component, data));

    public void RemoveComponent(EntityId entity, ComponentTypeId component) =>
        LogRefused(entity, component, LiveEntityEdits.Remove(world, entity, component));

    public void DeleteEntity(EntityId entity)
    {
        if (LiveEntityEdits.Delete(world, entity) is { } reason)
            logger.LogWarning("Not deleting {Entity}: {Reason}", entity, reason);
    }

    private void LogRefused(EntityId entity, ComponentTypeId component, string? reason)
    {
        if (reason is not null)
            logger.LogWarning("Not changing the {Component} of {Entity}: {Reason}",
                ComponentTypes.Find(component)?.Name ?? component.ToString(), entity, reason);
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
            using (var trace = pending.Trace == default ? default : instrumentation.BeginTrace("spawn execute", pending.Trace))
            {
                trace.Activity?.SetTag("transaction.late_ticks", tick - executeTick);
                pending.Transaction.Execute(tick);
                metrics.TransactionExecuted(tick - executeTick);
                ReportExecuted(pending, tick);
            }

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
        using var trace = pending.Trace == default ? default : instrumentation.BeginTrace("spawn report", pending.Trace);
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

    private void ReportExecuted(PendingTransaction pending, u64 tick)
    {
        try
        {
            pending.Coordinator.Executed(pending.Transaction.Id, config.Id, tick);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogDebug(e, "Coordinator of transaction {TransactionId} is gone; not reporting the execution",
                pending.Transaction.Id);
        }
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
}
