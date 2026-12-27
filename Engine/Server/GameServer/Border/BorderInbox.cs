using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Rpc;

namespace Engine.Server.GameServer.Border;

/// <summary>
/// One neighbour's connection to this worker. Calls are dispatched in the tick; they are only copied here and handled in
/// <see cref="BorderHandover.Tick"/> of the same tick.
/// </summary>
public sealed class BorderInbox(BorderHandover handover) : IBorder, IDisposable
{
    private ServerId _sender = ServerId.Invalid;

    public void Open(ServerId sender)
    {
        _sender = sender;
        Receive(new OpenMessage(sender, this));
    }

    /// <summary>The connection ended. Called on any thread.</summary>
    public void Dispose() => handover.Closed(this);

    public void Mirror(u64 tick, ReadOnlySpan<EntityId> entities, ReadOnlySpan<u8> components, ReadOnlySpan<u8> pieces) =>
        Receive(new MirrorMessage(_sender, tick, entities.ToArray(), components.ToArray(), pieces.ToArray()));

    public void MirrorStructure(EntityId entity, u32 cuts, ReadOnlySpan<u8> state) =>
        Receive(new StructureMessage(_sender, [entity], cuts, state.ToArray()));

    public void Move(u64 tick, ReadOnlySpan<EntityId> entities, ReadOnlySpan<MirrorMotion> motions) =>
        Receive(new MoveMessage(_sender, tick, entities.ToArray(), motions.ToArray()));

    public void Unmirror(ReadOnlySpan<EntityId> entities) => Receive(new UnmirrorMessage(_sender, entities.ToArray()));

    public void Offer(u64 tick, bool insist, ReadOnlySpan<EntityId> entities, ReadOnlySpan<u8> components,
        ReadOnlySpan<u8> pieces) =>
        Receive(new OfferMessage(_sender, tick, insist, entities.ToArray(), components.ToArray(), pieces.ToArray()));

    public void Check(u64 tick, ReadOnlySpan<EntityId> entities, ReadOnlySpan<HandoverPose> poses) =>
        Receive(new CheckMessage(_sender, tick, entities.ToArray(), poses.ToArray()));

    public void Took(ReadOnlySpan<EntityId> entities, ReadOnlySpan<EntityId> newIds) =>
        Receive(new TookMessage(_sender, entities.ToArray(), newIds.ToArray()));

    public void Refused(ReadOnlySpan<EntityId> entities, ReadOnlySpan<HandoverRefusal> reasons) =>
        Receive(new RefusedMessage(_sender, entities.ToArray(), reasons.ToArray()));

    private void Receive(BorderMessage message)
    {
        if (_sender != ServerId.Invalid) handover.Receive(message);
    }
}

internal abstract record BorderMessage(ServerId From, EntityId[] Entities);

internal sealed record OpenMessage(ServerId From, BorderInbox Inbox) : BorderMessage(From, []);

internal sealed record MirrorMessage(ServerId From, u64 Tick, EntityId[] Entities, u8[] Components, u8[] Pieces)
    : BorderMessage(From, Entities);

internal sealed record StructureMessage(ServerId From, EntityId[] Entities, u32 Cuts, u8[] State)
    : BorderMessage(From, Entities);

internal sealed record MoveMessage(ServerId From, u64 Tick, EntityId[] Entities, MirrorMotion[] Motions)
    : BorderMessage(From, Entities);

internal sealed record UnmirrorMessage(ServerId From, EntityId[] Entities) : BorderMessage(From, Entities);

internal sealed record OfferMessage(ServerId From, u64 Tick, bool Insist, EntityId[] Entities, u8[] Components, u8[] Pieces)
    : BorderMessage(From, Entities);

internal sealed record CheckMessage(ServerId From, u64 Tick, EntityId[] Entities, HandoverPose[] Poses)
    : BorderMessage(From, Entities);

internal sealed record TookMessage(ServerId From, EntityId[] Entities, EntityId[] NewIds) : BorderMessage(From, Entities);

internal sealed record RefusedMessage(ServerId From, EntityId[] Entities, HandoverRefusal[] Reasons)
    : BorderMessage(From, Entities);
