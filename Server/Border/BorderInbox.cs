using Common.Ecs;
using Common.SpacialPartitioning;
using Server.Common.Rpc;

namespace Server.Border;

/// <summary>
/// One neighbour's connection to this worker. Calls are dispatched in the tick; they are only copied here and handled in
/// <see cref="BorderHandover.Tick"/> of the same tick.
/// </summary>
public sealed class BorderInbox(BorderHandover handover) : IBorder
{
    private ServerId _sender = ServerId.Invalid;

    public void Open(ServerId sender) => _sender = sender;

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

internal sealed record OfferMessage(ServerId From, u64 Tick, bool Insist, EntityId[] Entities, u8[] Components, u8[] Pieces)
    : BorderMessage(From, Entities);

internal sealed record CheckMessage(ServerId From, u64 Tick, EntityId[] Entities, HandoverPose[] Poses)
    : BorderMessage(From, Entities);

internal sealed record TookMessage(ServerId From, EntityId[] Entities, EntityId[] NewIds) : BorderMessage(From, Entities);

internal sealed record RefusedMessage(ServerId From, EntityId[] Entities, HandoverRefusal[] Reasons)
    : BorderMessage(From, Entities);
