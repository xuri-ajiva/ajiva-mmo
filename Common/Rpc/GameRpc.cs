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

/// <summary>Served by game servers: round-trip measurement, answered with <see cref="ILatencyClient.Pong"/>.</summary>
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
/// Implemented by game clients: the chunks around the player and the entities in them. One system, so every call
/// arrives in the order the server made it. Span parameters are views into the received data and only valid
/// during the call.
/// </summary>
[RpcSystem("game.world", 2)]
public interface IWorldStream : IRpcSystem
{
    /// <summary>
    /// The client starts seeing <paramref name="coord"/>; <paramref name="entities"/> is its full membership and
    /// <paramref name="renderables"/> what each of them looks like, in the same order.
    /// </summary>
    void ChunkLoad(ChunkCoord coord, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<Renderable> renderables);

    /// <summary>
    /// Changes to a loaded chunk. Membership changes come first (<paramref name="removed"/>, then
    /// <paramref name="added"/>, with <paramref name="addedRenderables"/> in the same order). Then
    /// <paramref name="positions"/> has one entry per member, in membership order. Rotations and scales only cover
    /// the members listed in the matching index span, so a chunk update addresses at most 65535 members.
    /// </summary>
    void ChunkUpdate(ChunkCoord coord,
        ReadOnlySpan<NetEntId> added, ReadOnlySpan<Renderable> addedRenderables, ReadOnlySpan<NetEntId> removed,
        ReadOnlySpan<PositionChunkData> positions,
        ReadOnlySpan<RotationChunkData> rotations, ReadOnlySpan<u16> rotationIndices,
        ReadOnlySpan<ScaleChunkData> scales, ReadOnlySpan<u16> scaleIndices);

    /// <summary>The client stops seeing <paramref name="coord"/>.</summary>
    void ChunkUnload(ChunkCoord coord);

    void EntityDestroyed(NetEntId id);
}
