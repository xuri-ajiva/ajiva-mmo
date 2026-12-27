using System.Numerics;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Ecs;
using MemoryPack;
using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Rpc;

// Editor (and other tools) <-> a worker's management port. Game clients never get these.
// Worker <-> worker (IBorder) is at the end; the design is in docs/physics-plan.md, "P10 + P11 design".

/// <summary>
/// Served by workers to <c>Management</c> peers: spawn a prefab on several workers at the same tick, and change what
/// is there. The worker answers a spawn on <see cref="ISpawnCoordinator"/> on the same connection.
/// </summary>
[RpcSystem("worker.spawn", 4)]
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

    /// <summary>
    /// Gives one of the worker's own entities a component, or replaces the one it has. What <c>LiveEdits</c> rules out,
    /// and an entity that is gone by now, is only logged: the caller sees what the entity has in the world stream.
    /// </summary>
    /// <param name="data">The component as <see cref="ComponentType.ToData"/> writes it.</param>
    void SetComponent(EntityId entity, ComponentTypeId component, ReadOnlySpan<u8> data);

    /// <summary>Takes a component from one of the worker's own entities; as for <see cref="SetComponent"/>.</summary>
    void RemoveComponent(EntityId entity, ComponentTypeId component);

    /// <summary>Deletes one of the worker's own entities, unless it is a player's; as for <see cref="SetComponent"/>.</summary>
    void DeleteEntity(EntityId entity);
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

/// <summary>How a mirrored entity moves (<see cref="IBorder.Move"/>).</summary>
public readonly record struct MirrorMotion(HandoverPose Pose, Vector3 Linear, Vector3 Angular, bool Resting);

/// <summary>
/// Served by workers to <c>Cluster</c> peers. Mirrors: the sender's entities near the receiver's region, for the
/// receiver's to collide with (P10). Handover: entities that crossed into the receiver's region change hands (P11).
/// Each worker dials its neighbours and calls only on the connections it dialled, so a pair has two and answers go
/// back on the answering worker's own.
/// </summary>
/// <remarks>
/// <para>A new connection starts without mirrors, and the receiver deletes them when it ends.</para>
/// <para>The old owner offers an entity and goes on simulating and sending it. The new owner simulates a trial body
/// from the offered state; at the tick of the check it compares the two. If they agree the trial becomes its
/// entity (<see cref="Took"/>) and the old owner deletes its own; if not, nothing changes hands (<see cref="Refused"/>).
/// So one of them always has it.</para>
/// <para>Entities are named by the old owner's ids throughout. An offer without an answer is sent again; a receiver
/// that already took the entity answers <see cref="Took"/> again, so a lost connection doesn't leave two.</para>
/// </remarks>
[RpcSystem("cluster.border", 2)]
public interface IBorder : IRpcSystem
{
    /// <summary>First on every connection: who is calling.</summary>
    void Open(ServerId sender);

    /// <summary>
    /// The sender's entities that came near the receiver's region, or that changed in other ways than
    /// <see cref="Move"/> tells. Parameters as for <see cref="Offer"/>.
    /// </summary>
    void Mirror(u64 tick, ReadOnlySpan<EntityId> entities, ReadOnlySpan<u8> components, ReadOnlySpan<u8> pieces);

    /// <summary>
    /// The pieces of a mirrored <see cref="Destructible"/> that was cut, as <c>StructureCodec</c> writes them; after
    /// <see cref="Mirror"/>, and again after every cut.
    /// </summary>
    void MirrorStructure(EntityId entity, u32 cuts, ReadOnlySpan<u8> state);

    /// <summary>Where mirrored entities are at the start of <paramref name="tick"/>; only the ones whose motion changed.</summary>
    void Move(u64 tick, ReadOnlySpan<EntityId> entities, ReadOnlySpan<MirrorMotion> motions);

    /// <summary>
    /// The receiver's bodies can't touch them any more, or they no longer exist. Not sent for an entity that is offered to the receiver, which
    /// drops the mirror then.
    /// </summary>
    void Unmirror(ReadOnlySpan<EntityId> entities);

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
