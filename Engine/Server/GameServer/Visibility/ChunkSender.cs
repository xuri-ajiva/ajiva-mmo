using System.Runtime.InteropServices;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Interception;

namespace Engine.Server.GameServer.Visibility;

/// <summary>
/// One thread's share of a tick's chunk updates: first it serializes some of the chunks, then it queues the calls of
/// all senders for some of the players. Nobody else writes to those, so senders don't wait for each other.
/// </summary>
[ExcludeFromInterception]
public sealed class ChunkSender(NServerEcs world, RpcSystemRegistry registry)
{
    private readonly RpcCallBuffer<IWorldStream> _buffer = new(registry);
    private readonly ChunkUpdate _update = new();
    private readonly List<NetEntId> _removed = [];
    private readonly List<NetEntId> _moved = [];
    private readonly List<NetEntId> _added = [];
    private readonly List<RpcCall> _calls = [];
    private readonly Func<EntityId, ChunkCoord> _chunkOf = entity => world.Spacial.Get(entity).CurrentChunk;

    /// <summary>Chunk updates queued since <see cref="Reset"/>.</summary>
    public i64 Sent { get; private set; }

    /// <summary>Payload of those.</summary>
    public i64 SentBytes { get; private set; }

    /// <summary>The players that couldn't be given their calls.</summary>
    public List<(ConnectionContext Player, RpcException Error)> Failures { get; } = [];

    /// <summary>The chunks that don't fit a call. Nobody gets those.</summary>
    public List<(ChunkCoord Chunk, RpcException Error)> Unsendable { get; } = [];

    /// <summary>Starts a tick. The calls that this sender serialized in the last one end here.</summary>
    public void Reset()
    {
        _buffer.Clear();
        (Sent, SentBytes) = (0, 0);
        Failures.Clear();
        Unsendable.Clear();
    }

    /// <summary>Only reads the world. The call stays valid until <see cref="Reset"/>.</summary>
    /// <returns>Null if it was added to <see cref="Unsendable"/>.</returns>
    /// <param name="tick">The tick being sent; see <see cref="IWorldStream.ChunkLoad"/>.</param>
    public RpcCall? Serialize(ServerId server, in ChunkDelivery delivery, u64 tick)
    {
        try
        {
            return SerializeCall(server, delivery, tick);
        }
        catch (RpcException e)
        {
            Unsendable.Add((delivery.Coord, e));
            return null;
        }
    }

    private RpcCall SerializeCall(ServerId server, in ChunkDelivery delivery, u64 tick)
    {
        _update.Build(world, world.Grid.GridInfo, delivery.Coord, delivery.Chunk, delivery.Seen, _chunkOf);
        var added = Name(_update.Added, _added, server);
        var components = CollectionsMarshal.AsSpan(_update.Components);
        if (delivery.Seen == ChunkUpdate.NothingSeen) _buffer.Proxy.ChunkLoad(tick, delivery.Coord, added, components);
        else
        {
            _buffer.Proxy.ChunkUpdate(tick, delivery.Coord, Name(_update.Removed, _removed, server),
                Name(_update.Moved, _moved, server), CollectionsMarshal.AsSpan(_update.MovedTo), added, components);
        }

        return _buffer.Last;
    }

    /// <summary>Queues what was planned for a player.</summary>
    /// <param name="calls">The serialized <see cref="ChunkVisibility.Deliveries"/>.</param>
    public void SendTo(ConnectionContext player, ReadOnlySpan<RpcCall?> calls)
    {
        var view = player.View;
        _calls.Clear();
        foreach (var coord in view.Unloaded)
        {
            _buffer.Proxy.ChunkUnload(coord);
            _calls.Add(_buffer.Last);
        }

        var unloads = _calls.Count;
        var bytes = 0L;
        foreach (var delivery in view.Deliveries)
        {
            if (calls[delivery] is not { } call) continue;
            _calls.Add(call);
            bytes += call.Payload.Length;
        }

        try
        {
            player.Connection.StreamHandler.GetStreamFor<IWorldStream>().WriteMessages(CollectionsMarshal.AsSpan(_calls));
        }
        catch (RpcException e)
        {
            Failures.Add((player, e));
            return;
        }

        player.Backlog.Sent(bytes);
        Sent += _calls.Count - unloads;
        SentBytes += bytes;
    }

    private static ReadOnlySpan<NetEntId> Name(List<EntityId> entities, List<NetEntId> names, ServerId server)
    {
        names.Clear();
        foreach (var entity in entities) names.Add(new NetEntId(server, entity));
        return CollectionsMarshal.AsSpan(names);
    }
}
