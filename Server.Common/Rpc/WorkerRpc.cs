using System.Numerics;
using Common.Networking.Rpc;
using Common.SpacialPartitioning;
using Common.Ecs;
using MemoryPack;
using Common.Assets;

namespace Server.Common.Rpc;

// Editor (and other tools) <-> a worker's management port. Game clients never get these.
// Worker <-> worker (IBorder) is at the end; the design is in docs/physics-plan.md, "P10 + P11 design".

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

/// <summary>Why a worker didn't take an entity; it stays the sender's.</summary>
public enum HandoverRefusal : u8
{
    /// <summary>Its trial body went somewhere else than the sender's: something is in the way on one side only.</summary>
    Disagreed,

    /// <summary>The offer arrived too late to compare at the tick of the check; check later next time.</summary>
    Late,

    /// <summary>It isn't in the receiver's region.</summary>
    Elsewhere,
}

/// <summary>Where a body is, for comparing it (<see cref="IBorder.Check"/>).</summary>
public readonly record struct HandoverPose(Vector3 Position, Quaternion Rotation);

/// <summary>
/// Served by workers to <c>Cluster</c> peers: entities that crossed into the receiver's region are handed over (P11).
/// Each worker dials its neighbours and calls only on the connections it dialled, so a pair has two and answers go
/// back on the answering worker's own.
/// </summary>
/// <remarks>
/// <para>The old owner offers an entity and goes on simulating and sending it. The new owner simulates a trial body
/// from the offered state; at the tick of the check it compares the two. If they agree the trial becomes its
/// entity (<see cref="Took"/>) and the old owner deletes its own; if not, nothing changes hands (<see cref="Refused"/>).
/// So one of them always has it.</para>
/// <para>Entities are named by the old owner's ids throughout. An offer without an answer is sent again; a receiver
/// that already took the entity answers <see cref="Took"/> again, so a lost connection doesn't leave two.</para>
/// </remarks>
[RpcSystem("cluster.border", 1)]
public interface IBorder : IRpcSystem
{
    /// <summary>First on every connection: who is calling.</summary>
    void Open(ServerId sender);

    /// <param name="tick">The tick at whose start the components are the entities'.</param>
    /// <param name="insist">
    /// Take them without a trial. For entities refused before: past the border, the receiver's world is the right one.
    /// </param>
    /// <param name="components"><see cref="EntityColumns"/> of all <see cref="ComponentSync.Workers"/> components.</param>
    /// <param name="pieces">
    /// Of each entity its pieces if it is a <see cref="LoosePart"/>, else none (<c>StructureCodec.WriteGroups</c>).
    /// Empty if there is no part among them.
    /// </param>
    void Offer(u64 tick, bool insist, ReadOnlySpan<EntityId> entities, ReadOnlySpan<u8> components, ReadOnlySpan<u8> pieces);

    /// <summary>Where offered entities are at the start of <paramref name="tick"/>, for the receiver to compare.</summary>
    void Check(u64 tick, ReadOnlySpan<EntityId> entities, ReadOnlySpan<HandoverPose> poses);

    /// <summary>The caller has the entities now, as <paramref name="newIds"/>.</summary>
    void Took(ReadOnlySpan<EntityId> entities, ReadOnlySpan<EntityId> newIds);

    void Refused(ReadOnlySpan<EntityId> entities, ReadOnlySpan<HandoverRefusal> reasons);
}
