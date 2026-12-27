using System.Diagnostics;
using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;

namespace Engine.Client.Core.Networking;

/// <summary>Calls from every game server, dispatched on the frame loop's thread.</summary>
public partial class ClientNetworkManager : IWorldStream, ILatencyClient, INetworkLatencyClient
{
    public void OwnEntity(NetEntId entity) => GameLogic.HandleOwnEntity(entity);

    public void ChunkLoad(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<u8> components)
    {
        if (!entities.IsEmpty) LearnServer(entities[0].Server);
        GameLogic.HandleChunkLoad(tick, coord, entities, components);
    }

    public void ChunkUpdate(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> removed, ReadOnlySpan<NetEntId> moved,
        ReadOnlySpan<ChunkCoord> movedTo, ReadOnlySpan<NetEntId> added, ReadOnlySpan<u8> components)
    {
        if (!added.IsEmpty) LearnServer(added[0].Server);
        GameLogic.HandleChunkUpdate(tick, coord, removed, moved, movedTo, added, components);
    }

    public void StructureCut(u64 tick, NetEntId structure, u32 cut, CutTool tool, ReadOnlySpan<i32> removed, i32 added,
        i32 loose)
    {
        LearnServer(structure.Server);
        using var sync = GameLogic.World.Sync.EnterScope();
        destruction?.OnCut(structure, cut, tool, removed, added, loose);
    }

    public void StructureState(u64 tick, NetEntId structure, u32 cuts, ReadOnlySpan<u8> state)
    {
        LearnServer(structure.Server);
        using var sync = GameLogic.World.Sync.EnterScope();
        destruction?.OnState(structure, cuts, state);
    }

    public void Transferred(u64 tick, ReadOnlySpan<NetEntId> from, ReadOnlySpan<NetEntId> to) =>
        GameLogic.HandleTransferred(from, to);

    public void PartState(u64 tick, NetEntId part, ReadOnlySpan<u8> pieces)
    {
        using var sync = GameLogic.World.Sync.EnterScope();
        destruction?.OnPart(part, pieces);
    }

    /// <summary>
    /// Entities name the server that sent them, so requests about them go back on the connection they came on; only
    /// works while one of its calls is dispatched.
    /// </summary>
    private void LearnServer(ServerId server)
    {
        if (destruction is null) return;
        using var sync = GameLogic.World.Sync.EnterScope();
        if (!destruction.KnowsServer(server)) destruction.LearnServer(server, this.GetProxy<IDestruction>());
    }

    /// <summary>Asks every connected server for a house; the one whose region it is in builds it (<see cref="IDestruction.Build"/>).</summary>
    /// <returns>Whether any server was asked.</returns>
    public bool BuildStructure(Vector3 at, f32 yaw, u8 width, u8 depth, u8 rows) =>
        AskServers("build", server => server.Destruction.Build(at, yaw, width, depth, rows)) > 0;

    /// <summary>Asks every connected server to cut its structures with a world-space tool; see <see cref="IDestruction.Cut"/>.</summary>
    /// <returns>How many servers were asked.</returns>
    public i32 CutStructures(CutTool tool) => AskServers("cut", server => server.Destruction.Cut(tool));

    /// <inheritdoc cref="IPlayerInput.Hold"/>
    public void HoldBody(NetEntId entity, Vector3 at) => AskServers("hold", server => server.Input.Hold(entity, at));

    /// <inheritdoc cref="IPlayerInput.Release"/>
    public void ReleaseBody(NetEntId entity) => AskServers("release", server => server.Input.Release(entity));

    /// <inheritdoc cref="IPlayerInput.Throw"/>
    public void ThrowBody(NetEntId entity, Vector3 velocity) =>
        AskServers("throw", server => server.Input.Throw(entity, velocity));

    private i32 AskServers(string what, Action<ClientConnectionContext> ask)
    {
        var asked = 0;
        foreach (var context in _clients.Values)
        {
            if (!context.Client.IsConnected) continue;
            try
            {
                ask(context);
                asked++;
            }
            catch (RpcException e)
            {
                logger.LogDebug(e, "Could not ask {Server} to {What}", context.Endpoint, what);
            }
        }

        return asked;
    }

    public void ChunkUnload(ChunkCoord coord) => GameLogic.HandleChunkUnload(coord);

    /// <summary>The tick-dispatched round trip; see <see cref="ILatency"/>.</summary>
    void ILatencyClient.Pong(i64 clientTimestamp)
    {
        LastRtt = Stopwatch.GetElapsedTime(clientTimestamp);
        _rttMeter?.Record(LastRtt.TotalMilliseconds);
    }

    /// <summary>The network round trip; see <see cref="INetworkLatency"/>. Runs on a network thread.</summary>
    void INetworkLatencyClient.Pong(i64 clientTimestamp)
    {
        var rtt = Stopwatch.GetElapsedTime(clientTimestamp);
        Interlocked.Exchange(ref _lastNetworkRttTicks, rtt.Ticks);
        _networkRttMeter?.Record(rtt.TotalMilliseconds);
    }
}
