using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using MemoryPack;

namespace Engine.Common.Core.Rpc;

// Game client <-> game server (a worker's game port). The client funnels every game server's calls into the same
// implementation and dispatches them from its frame loop; the server dispatches from its tick, under the world lock.

/// <summary>Served by game servers to <c>Public</c> and <c>Management</c> peers: the player's own input.</summary>
[RpcSystem("game.player", 3)]
public interface IPlayerInput : IRpcSystem
{
    /// <summary>Where the player is and how fast it moves; also decides which chunks the server streams to this client.</summary>
    void Move(Position position, Rotation rotation, Vector3 velocity);

    /// <summary>
    /// Holds one of this server's dynamic bodies at <paramref name="at"/> for half a second, so a client that holds on
    /// repeats it. Servers ignore entities that aren't theirs; an entity that crosses a border has a new name there.
    /// </summary>
    void Hold(NetEntId entity, Vector3 at);

    /// <summary>Lets go of a held body, which keeps its speed.</summary>
    void Release(NetEntId entity);

    /// <summary>Sends off one of this server's dynamic bodies, held or not.</summary>
    void Throw(NetEntId entity, Vector3 velocity);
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
[RpcSystem("game.world", 8)]
public interface IWorldStream : IRpcSystem
{
    /// <summary>
    /// Names this client's own player entity on the sending server, so the client doesn't collide with itself or draw
    /// its own body in first person. Sent with <see cref="EntityId.Invalid"/> when the player leaves this server's
    /// region.
    /// </summary>
    void OwnEntity(NetEntId entity);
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

    /// <summary>
    /// Entities another server took over: the one called <paramref name="from"/>[i] is <paramref name="to"/>[i] from now
    /// on, so the client keeps the one it has. Both servers say it, the new owner before the chunk that adds
    /// <paramref name="to"/>, the old one before the chunk that removes <paramref name="from"/>; either may come first.
    /// </summary>
    void Transferred(u64 tick, ReadOnlySpan<NetEntId> from, ReadOnlySpan<NetEntId> to);

    /// <summary>
    /// A <see cref="Destructible"/> the client sees was cut: it cuts its copy with <paramref name="tool"/> and checks
    /// it got what the server got. If not, or if it missed a cut, it asks for the pieces
    /// (<see cref="IDestruction.RequestStructure"/>). Comes before the chunk update that adds the loose parts.
    /// </summary>
    /// <param name="cut">The structure's cut count before this one (<see cref="Destructible.Cuts"/>).</param>
    /// <param name="tool">In the structure's own frame, so both ends cut with the same numbers.</param>
    /// <param name="removed">The pieces the cut took, by index.</param>
    /// <param name="added">How many pieces it made; they go after the existing ones.</param>
    /// <param name="loose">How many groups came loose; they get the next group numbers (<see cref="LoosePart.Group"/>).</param>
    void StructureCut(u64 tick, NetEntId structure, u32 cut, CutTool tool, ReadOnlySpan<i32> removed, i32 added, i32 loose);

    /// <summary>
    /// The pieces of a <see cref="Destructible"/>, as asked for with <see cref="IDestruction.RequestStructure"/>:
    /// standing pieces by index (gaps included) and every loose group, as <c>StructureCodec</c> writes them.
    /// </summary>
    /// <param name="cuts">The cut count they are after.</param>
    void StructureState(u64 tick, NetEntId structure, u32 cuts, ReadOnlySpan<u8> state);

    /// <summary>
    /// The pieces of one <see cref="LoosePart"/>, as asked for with <see cref="IDestruction.RequestPart"/>, as
    /// <c>StructureCodec.WriteGroups</c> writes them.
    /// </summary>
    void PartState(u64 tick, NetEntId part, ReadOnlySpan<u8> pieces);
}

/// <summary>What a cut takes out: everything on one side of a plane, or a round beam.</summary>
public enum CutToolKind : u8
{
    /// <summary>A plane through <see cref="CutTool.Origin"/> with normal <see cref="CutTool.Direction"/>; a thin slab is removed.</summary>
    Plane,

    /// <summary>
    /// A cylinder of <see cref="CutTool.Radius"/> centred on <see cref="CutTool.Origin"/>, reaching the length of
    /// <see cref="CutTool.Direction"/> each way along it.
    /// </summary>
    Beam,
}

/// <summary>A cutting tool in some frame (world space or a structure's).</summary>
[MemoryPackable]
public readonly partial record struct CutTool(CutToolKind Kind, Vector3 Origin, Vector3 Direction, f32 Radius);

/// <summary>
/// Served by game servers to <c>Public</c> and <c>Management</c> peers: destruction. Building and cutting are for the
/// demo and the editor (P13.1); a game will fire its tools through its own rules.
/// </summary>
[RpcSystem("game.destruction", 2)]
public interface IDestruction : IRpcSystem
{
    /// <summary>Asks for <see cref="IWorldStream.StructureState"/> of one of this server's structures.</summary>
    void RequestStructure(NetEntId structure);

    /// <summary>
    /// Asks for <see cref="IWorldStream.PartState"/> of a loose part this server has, for a client that doesn't have the
    /// structure it came from, such as after the part crossed into another server's region.
    /// </summary>
    void RequestPart(NetEntId part);

    /// <summary>
    /// Builds a block house standing at <paramref name="at"/>, turned <paramref name="yaw"/> radians about Y. A server
    /// ignores it outside its region, so ask all of them.
    /// </summary>
    void Build(Vector3 at, f32 yaw, u8 width, u8 depth, u8 rows);

    /// <summary>Cuts every structure of this server that <paramref name="tool"/> (in world space) reaches.</summary>
    void Cut(CutTool tool);
}
