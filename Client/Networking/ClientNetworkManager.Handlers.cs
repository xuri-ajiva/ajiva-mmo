using System.Diagnostics;
using Common.Ecs;
using Common.Rpc;
using Common.SpacialPartitioning;

namespace Client.Networking;

/// <summary>Calls from every game server, dispatched on the frame loop's thread.</summary>
public partial class ClientNetworkManager : IWorldStream, ILatencyClient
{
    public void ChunkLoad(ChunkCoord coord, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<Renderable> renderables)
        => GameLogic.HandleChunkLoad(coord, entities, renderables);

    public void ChunkUpdate(ChunkCoord coord,
        ReadOnlySpan<NetEntId> added, ReadOnlySpan<Renderable> addedRenderables, ReadOnlySpan<NetEntId> removed,
        ReadOnlySpan<PositionChunkData> positions,
        ReadOnlySpan<RotationChunkData> rotations, ReadOnlySpan<u16> rotationIndices,
        ReadOnlySpan<ScaleChunkData> scales, ReadOnlySpan<u16> scaleIndices)
        => GameLogic.HandleChunkUpdate(coord, added, addedRenderables, removed, positions, rotations, rotationIndices,
            scales, scaleIndices);

    public void ChunkUnload(ChunkCoord coord) => GameLogic.HandleChunkUnload(coord);

    public void EntityDestroyed(NetEntId id) => GameLogic.HandleEntityDestroyed(id);

    public void Pong(i64 clientTimestamp)
    {
        LastRtt = Stopwatch.GetElapsedTime(clientTimestamp);
        _rttMeter?.Record(LastRtt.TotalMilliseconds);
    }
}
