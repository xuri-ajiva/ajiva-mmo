using System.Diagnostics;
using Common.Ecs;
using Common.Rpc;
using Common.SpacialPartitioning;

namespace Client.Networking;

/// <summary>Calls from every game server, dispatched on the frame loop's thread.</summary>
public partial class ClientNetworkManager : IWorldStream, ILatencyClient, INetworkLatencyClient
{
    public void ChunkLoad(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<u8> components)
        => GameLogic.HandleChunkLoad(tick, coord, entities, components);

    public void ChunkUpdate(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> removed, ReadOnlySpan<NetEntId> moved,
        ReadOnlySpan<ChunkCoord> movedTo, ReadOnlySpan<NetEntId> added, ReadOnlySpan<u8> components)
        => GameLogic.HandleChunkUpdate(tick, coord, removed, moved, movedTo, added, components);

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
