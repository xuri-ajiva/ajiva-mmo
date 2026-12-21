using System.Diagnostics;
using System.Numerics;
using Common.Ecs;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.SpacialPartitioning;

namespace Client.Networking;

/// <summary>Calls from every game server, dispatched on the frame loop's thread.</summary>
public partial class ClientNetworkManager : IWorldStream, ILatencyClient, INetworkLatencyClient
{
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

    /// <summary>Asks the server the player is on to build a house; see <see cref="IDestruction.Build"/>.</summary>
    public bool BuildStructure(Vector3 at, f32 yaw, u8 width, u8 depth, u8 rows)
    {
        if (_primaryContext is not { Client.IsConnected: true } primary) return false;
        primary.Destruction.Build(at, yaw, width, depth, rows);
        return true;
    }

    /// <summary>Asks every connected server to cut its structures with a world-space tool; see <see cref="IDestruction.Cut"/>.</summary>
    /// <returns>How many servers were asked.</returns>
    public i32 CutStructures(CutTool tool)
    {
        var asked = 0;
        foreach (var context in _clients.Values)
        {
            if (!context.Client.IsConnected) continue;
            try
            {
                context.Destruction.Cut(tool);
                asked++;
            }
            catch (RpcException e)
            {
                logger.LogDebug(e, "Could not ask {Server} to cut", context.Endpoint);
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
