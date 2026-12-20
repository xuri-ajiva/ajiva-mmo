using System.Numerics;
using Common.Networking.Rpc;
using Common.SpacialPartitioning;
using Common.Ecs;
using MemoryPack;
using Common.Assets;

namespace Server.Common.Rpc;

// Editor (and other tools) <-> a worker's management port. Game clients never get these.
// TODO: worker <-> worker (border proxies or entity migration) is not designed yet; see docs/worker-to-worker-plan.md.

/// <summary>
/// Served by workers to <c>Management</c> peers: spawn a prefab on several workers at the same tick. The worker
/// answers on <see cref="ISpawnCoordinator"/> on the same connection.
/// </summary>
[RpcSystem("worker.spawn", 2)]
public interface IWorkerSpawn : IRpcSystem
{
    /// <summary>
    /// The worker loads <paramref name="prefab"/> from the catalog at <paramref name="revision"/> (0 = the latest it
    /// sees; pass one revision to every worker so they spawn the same thing) and answers
    /// <see cref="ISpawnCoordinator.Prepared"/> or <see cref="ISpawnCoordinator.Failed"/>. Nothing is spawned until
    /// <see cref="Execute"/>.
    /// </summary>
    void Prepare(TransactionId transaction, AssetId prefab, u64 revision, Vector3 min, Vector3 max, f32 spacing);

    /// <summary>Spawn at <paramref name="tick"/>; a worker already past it spawns on its next tick.</summary>
    void Execute(TransactionId transaction, u64 tick);

    /// <summary>Forget a prepared transaction, for example because another worker failed.</summary>
    void Abort(TransactionId transaction);
}

/// <summary>Implemented by tools that spawn (the editor); called by workers after <see cref="IWorkerSpawn.Prepare"/>.</summary>
[RpcSystem("worker.spawn.coordinator", 2)]
public interface ISpawnCoordinator : IRpcSystem
{
    /// <summary>The worker can spawn from <paramref name="readyTick"/> on.</summary>
    void Prepared(TransactionId transaction, ServerId server, u64 readyTick);

    /// <summary>The worker dropped the transaction; it won't spawn even if <see cref="IWorkerSpawn.Execute"/> follows.</summary>
    void Failed(TransactionId transaction, ServerId server, string reason);

    /// <summary>The worker spawned at <paramref name="tick"/>; later than the agreed tick if it got there late.</summary>
    void Executed(TransactionId transaction, ServerId server, u64 tick);
}

/// <summary>Served by workers to <c>Management</c> peers: diagnostics for tools.</summary>
[RpcSystem("worker.diagnostics", 2)]
public interface IWorkerDiagnostics : IRpcSystem
{
    /// <summary>
    /// Traces the worker's tick <paramref name="tick"/> as part of the caller's trace. Ticks are global: every worker
    /// runs the same tick at the same moment (<see cref="IClusterClock"/>), so asking each worker for the same tick
    /// traces one moment of the whole cluster. Only has an effect when called while tracing (see
    /// <c>Instrumentation.BeginTrace</c>), because the trace travels with the call.
    /// </summary>
    /// <param name="tick">The global tick; 0, or one that already passed when the call arrives, means the next one.</param>
    void TraceTick(u64 tick);
}

[MemoryPackable]
public partial record struct TransactionId(Guid Id);
