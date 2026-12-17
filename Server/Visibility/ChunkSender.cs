using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Common;
using Common.Ecs;
using Common.Networking.Link;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.SpacialPartitioning;
using Interception;

namespace Server.Visibility;

/// <summary>Serializes chunks and sends each to its viewers. One per thread; only reads the world.</summary>
[ExcludeFromInterception]
public sealed class ChunkSender(NServerEcs world, RpcSystemRegistry registry)
{
    private readonly LinkMulticast<IWorldStream> _multicast = new(registry);
    private readonly ChunkUpdate _update = new();
    private readonly List<NetEntId> _removed = [];
    private readonly List<NetEntId> _moved = [];
    private readonly List<NetEntId> _added = [];

    /// <summary>Calls that arrived at a connection since <see cref="Reset"/>.</summary>
    public i64 Sent { get; private set; }

    /// <summary>Entity data in those calls.</summary>
    public i64 SentBytes { get; private set; }

    /// <summary>The connections that didn't take a call.</summary>
    public List<(IRpcContext Target, ChunkCoord Chunk, RpcException Error)> Failures { get; } = [];

    /// <summary>Who the next <see cref="Send"/> is for.</summary>
    public List<IRpcContext> Targets => _multicast.Targets;

    public void Reset()
    {
        (Sent, SentBytes) = (0, 0);
        Failures.Clear();
    }

    public void Send(ServerId server, in ChunkDelivery delivery)
    {
        var (coord, chunk, seen, _, _) = delivery;
        _update.Build(world, world.Grid.GridInfo, coord, chunk, seen);
        var added = Name(_update.Added, _added, server);
        var components = CollectionsMarshal.AsSpan(_update.Components);
        if (seen == ChunkUpdate.NothingSeen) _multicast.Proxy.ChunkLoad(coord, added, components);
        else
        {
            _multicast.Proxy.ChunkUpdate(coord, Name(_update.Removed, _removed, server),
                Name(_update.Moved, _moved, server), added, components);
        }

        foreach (var (target, error) in _multicast.Failures) Failures.Add((target, coord, error));
        var reached = Targets.Count - _multicast.Failures.Count;
        Sent += reached;
        var names = _update.Removed.Count + _update.Moved.Count + _update.Added.Count;
        SentBytes += reached * ((i64)names * Unsafe.SizeOf<NetEntId>() + components.Length);
    }

    private static ReadOnlySpan<NetEntId> Name(List<EntityId> entities, List<NetEntId> names, ServerId server)
    {
        names.Clear();
        foreach (var entity in entities) names.Add(new NetEntId(server, entity));
        return CollectionsMarshal.AsSpan(names);
    }
}
