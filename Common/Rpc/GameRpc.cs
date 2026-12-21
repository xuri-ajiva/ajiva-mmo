using Common.Ecs;
using Common.Networking.Rpc;
using Common.SpacialPartitioning;

namespace Common.Rpc;

// Game client <-> game server (a worker's game port). The client funnels every game server's calls into the same
// implementation and dispatches them from its frame loop; the server dispatches from its tick, under the world lock.

/// <summary>Served by game servers to <c>Public</c> and <c>Management</c> peers: the player's own input.</summary>
[RpcSystem("game.player", 1)]
public interface IPlayerInput : IRpcSystem
{
    /// <summary>Where the player is; also decides which chunks the server streams to this client.</summary>
    void Move(Position position, Rotation rotation);
}

/// <summary>
/// Served by game servers: round-trip measurement, answered with <see cref="ILatencyClient.Pong"/>. Both ends
/// dispatch it with the rest of the game (the server in its tick, the client in its frame), so it measures how long
/// input takes to get a reaction; <see cref="INetworkLatency"/> measures the network alone.
/// </summary>
[RpcSystem("game.latency", 1)]
public interface ILatency : IRpcSystem
{
    /// <param name="clientTimestamp">The client's own <c>Stopwatch</c> timestamp; the server only echoes it.</param>
    void Ping(i64 clientTimestamp);
}

/// <summary>Implemented by game clients.</summary>
[RpcSystem("game.latency.client", 1)]
public interface ILatencyClient : IRpcSystem
{
    void Pong(i64 clientTimestamp);
}

/// <summary>
/// Served by game servers: the network round trip, answered with <see cref="INetworkLatencyClient.Pong"/> as soon as
/// the ping arrives, without waiting for the tick.
/// </summary>
[RpcSystem("game.latency.network", 1, Dispatch = RpcDispatch.OnArrival)]
public interface INetworkLatency : IRpcSystem
{
    /// <param name="clientTimestamp">The client's own <c>Stopwatch</c> timestamp; the server only echoes it.</param>
    void Ping(i64 clientTimestamp);
}

/// <summary>Implemented by game clients, dispatched as it arrives (on a network thread), not in the frame.</summary>
[RpcSystem("game.latency.network.client", 1, Dispatch = RpcDispatch.OnArrival)]
public interface INetworkLatencyClient : IRpcSystem
{
    void Pong(i64 clientTimestamp);
}

/// <summary>
/// Implemented by game clients: the chunks around the player and the entities in them. One system, so every call
/// arrives in the order the server made it. Span parameters are views into the received data and only valid
/// during the call.
/// </summary>
/// <remarks>
/// Components travel as <see cref="EntityColumns"/> for <see cref="ComponentSync.Clients"/>, with the chunk's
/// <see cref="WireFrame"/>. Their members are the chunk's, in the order they joined, so both ends keep that order. The
/// contract therefore doesn't name any component, and a server can send ones it loaded after the client connected.
/// </remarks>
[RpcSystem("game.world", 5)]
public interface IWorldStream : IRpcSystem
{
    /// <summary>
    /// The client starts seeing <paramref name="coord"/>, or sees it from scratch: <paramref name="entities"/> is its
    /// full membership and <paramref name="components"/> has everything about them.
    /// </summary>
    /// <param name="tick">
    /// The cluster tick whose start the components describe (chunks are sent before that tick's physics). Clients
    /// move what they receive forward from there to their own tick.
    /// </param>
    void ChunkLoad(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<u8> components);

    /// <summary>
    /// Changes to a loaded chunk since the last call for it. First <paramref name="removed"/> and
    /// <paramref name="moved"/> leave, then <paramref name="added"/> join at the end. <paramref name="components"/> is
    /// about the members after that: what changed for the ones that stayed, everything for the added ones.
    /// </summary>
    /// <param name="tick">As for <see cref="ChunkLoad"/>.</param>
    /// <param name="removed">Entities that no longer exist.</param>
    /// <param name="moved">
    /// Entities that are in another chunk now. Chunks are sent at different paces, so the one that adds them may have
    /// come before or may take a moment.
    /// </param>
    /// <param name="movedTo">
    /// The chunk each of <paramref name="moved"/> is in now. If the client doesn't have that chunk, the entity left its
    /// view.
    /// </param>
    void ChunkUpdate(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> removed, ReadOnlySpan<NetEntId> moved,
        ReadOnlySpan<ChunkCoord> movedTo, ReadOnlySpan<NetEntId> added, ReadOnlySpan<u8> components);

    /// <summary>The client stops seeing <paramref name="coord"/>.</summary>
    void ChunkUnload(ChunkCoord coord);
}
