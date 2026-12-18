using System.Diagnostics;
using Common.Ecs;
using Common.Rpc;
using Common.SpacialPartitioning;

namespace Client.Networking;

/// <summary>Calls from every game server, dispatched on the frame loop's thread.</summary>
public partial class ClientNetworkManager : IWorldStream, ILatencyClient
{
    public void ChunkLoad(ChunkCoord coord, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<u8> components)
        => GameLogic.HandleChunkLoad(coord, entities, components);

    public void ChunkUpdate(ChunkCoord coord, ReadOnlySpan<NetEntId> removed, ReadOnlySpan<NetEntId> moved,
        ReadOnlySpan<ChunkCoord> movedTo, ReadOnlySpan<NetEntId> added, ReadOnlySpan<u8> components)
        => GameLogic.HandleChunkUpdate(coord, removed, moved, movedTo, added, components);

    public void ChunkUnload(ChunkCoord coord) => GameLogic.HandleChunkUnload(coord);

    public void Pong(i64 clientTimestamp)
    {
        LastRtt = Stopwatch.GetElapsedTime(clientTimestamp);
        _rttMeter?.Record(LastRtt.TotalMilliseconds);
    }
}
