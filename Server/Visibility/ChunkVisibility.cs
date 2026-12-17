using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Common.SpacialPartitioning;
using Common.Systems;
using Interception;

namespace Server.Visibility;

/// <summary>One chunk for the players that have the same version of it.</summary>
/// <param name="Seen">That version, or <see cref="ChunkUpdate.NothingSeen"/>.</param>
/// <param name="First">Where its viewers start; see <see cref="ChunkVisibility.Viewers"/>.</param>
public readonly record struct ChunkDelivery(ChunkCoord Coord, SpatialChunk Chunk, u32 Seen, i32 First, i32 Count);

/// <summary>
/// Decides which player gets which chunk in a tick. Who can see what is worked out from scratch every time, from
/// positions alone. Only what a player already has is kept, in its <see cref="ChunkViewer"/>.
/// </summary>
/// <remarks>
/// An update has everything since the version the player has seen, so leaving a player or a chunk out of any number of
/// plans only delays it.
/// </remarks>
[ExcludeFromInterception]
public sealed class ChunkVisibility
{
    /// <summary>Chunks are looked up in cubes of this many per axis, as most of a player's range is usually empty.</summary>
    private const i32 RegionShift = 3;

    private readonly Action<i32> _findDue;
    private readonly Action<i32> _sortViewers;

    private readonly Dictionary<ChunkCoord, i32> _regionOf = [];
    private readonly List<i32> _regionStarts = [];
    private readonly List<(i32 Region, ChunkCoord Coord, SpatialChunk Chunk)> _unordered = [];
    private (ChunkCoord Coord, SpatialChunk Chunk)[] _chunks = [];
    private i32 _chunkCount;

    private IReadOnlyList<ChunkViewer> _viewers = [];

    /// <summary>Counts plans for <see cref="ChunkPacing"/>. Not the server's tick: a late server skips some of those.</summary>
    private u32 _round;

    private u32 _version;

    /// <summary>Per chunk its viewers as <c>seen &lt;&lt; 32 | viewer</c>, so sorting puts equal versions together.</summary>
    private u64[] _requests = [];

    /// <summary>Where each chunk's part of <see cref="_requests"/> starts, and one more for the end.</summary>
    private i32[] _requestStarts = [];

    private readonly List<ChunkDelivery> _deliveries = [];

    public ChunkVisibility()
    {
        _findDue = FindDue;
        _sortViewers = chunk => _requests.AsSpan(_requestStarts[chunk].._requestStarts[chunk + 1]).Sort();
    }

    /// <summary>The last plan.</summary>
    public IReadOnlyList<ChunkDelivery> Deliveries => _deliveries;

    /// <summary>
    /// Fills <see cref="Deliveries"/> and each viewer's <see cref="ChunkViewer.Unloaded"/>, and notes in
    /// <see cref="ChunkViewer.Seen"/> that the viewers have what is planned: the caller must send all of it.
    /// </summary>
    /// <param name="grid">Must not change until the plan is sent.</param>
    /// <param name="version">The version the grid covers; see <see cref="NServerEcs.UpdateGrid"/>.</param>
    public void Plan(SpacialGrid grid, IReadOnlyList<ChunkViewer> viewers, u32 version)
    {
        _deliveries.Clear();
        _round++;
        if (viewers.Count == 0) return;
        (_viewers, _version) = (viewers, version);
        IndexChunks(grid);
        LoopThreads.Shared.For(viewers.Count, _findDue);
        GroupByChunk();
        LoopThreads.Shared.For(_chunkCount, _sortViewers);
        CollectDeliveries();
        _viewers = [];
    }

    /// <summary>Who gets a delivery; <see cref="Viewer"/> turns an entry into the index of a planned viewer.</summary>
    public ReadOnlySpan<u64> Viewers(in ChunkDelivery delivery) => _requests.AsSpan(delivery.First, delivery.Count);

    public static i32 Viewer(u64 entry) => (i32)(u32)entry;

    /// <summary>Orders the chunks by region.</summary>
    private void IndexChunks(SpacialGrid grid)
    {
        _regionOf.Clear();
        _regionStarts.Clear();
        _unordered.Clear();
        foreach (var (coord, chunk) in grid.Chunks)
        {
            ref var region = ref CollectionsMarshal.GetValueRefOrAddDefault(_regionOf, Region(coord), out var known);
            if (!known)
            {
                region = _regionStarts.Count;
                _regionStarts.Add(0);
            }

            _regionStarts[region]++;
            _unordered.Add((region, coord, chunk));
        }

        _chunkCount = _unordered.Count;
        if (_chunks.Length < _chunkCount) _chunks = new (ChunkCoord, SpatialChunk)[_chunkCount * 2];
        _regionStarts.Add(0);
        var ends = CollectionsMarshal.AsSpan(_regionStarts);
        CountsToEnds(ends);
        // Filling each region from its end leaves its start behind.
        foreach (var (region, coord, chunk) in _unordered) _chunks[--ends[region]] = (coord, chunk);
    }

    private static ChunkCoord Region(ChunkCoord chunk) =>
        new(chunk.X >> RegionShift, chunk.Y >> RegionShift, chunk.Z >> RegionShift, 0);

    private static void CountsToEnds(Span<i32> counts)
    {
        var sum = 0;
        foreach (ref var count in counts) count = sum += count;
    }

    private void FindDue(i32 index)
    {
        var viewer = _viewers[index];
        viewer.Due.Clear();
        viewer.Unloaded.Clear();
        if (viewer.CheckedAt != viewer.Chunk) DropFarChunks(viewer);

        var at = viewer.Chunk;
        var min = Region(new ChunkCoord(at.X - ChunkPacing.KeepRange, at.Y - ChunkPacing.KeepRange,
            at.Z - ChunkPacing.KeepRange, 0));
        var max = Region(new ChunkCoord(at.X + ChunkPacing.KeepRange, at.Y + ChunkPacing.KeepRange,
            at.Z + ChunkPacing.KeepRange, 0));
        for (var x = min.X; x <= max.X; x++)
        for (var y = min.Y; y <= max.Y; y++)
        for (var z = min.Z; z <= max.Z; z++)
        {
            if (_regionOf.TryGetValue(new ChunkCoord(x, y, z, 0), out var region))
                FindDue(viewer, _regionStarts[region], _regionStarts[region + 1]);
        }
    }

    private void FindDue(ChunkViewer viewer, i32 first, i32 end)
    {
        for (var index = first; index < end; index++)
        {
            ref readonly var entry = ref _chunks[index];
            var distance = viewer.Chunk.PosDistanceTo(entry.Coord);
            if (distance > ChunkPacing.KeepRange || !ChunkPacing.IsDue(entry.Coord, distance, _round)) continue;

            ref var known = ref CollectionsMarshal.GetValueRefOrNullRef(viewer.Seen, entry.Coord);
            if (Unsafe.IsNullRef(ref known))
            {
                if (distance > ChunkPacing.LoadRange || entry.Chunk.Entities.IsEmpty) continue;
                viewer.Seen.Add(entry.Coord, _version);
                viewer.Due.Add((index, ChunkUpdate.NothingSeen));
                continue;
            }

            var seen = known;
            // Also if nothing changed: players with equal versions share the next delivery.
            known = _version;
            if (seen >= entry.Chunk.LastChanged) continue;
            viewer.Due.Add((index, entry.Chunk.RemembersSince(seen) ? seen : ChunkUpdate.NothingSeen));
        }
    }

    private static void DropFarChunks(ChunkViewer viewer)
    {
        viewer.CheckedAt = viewer.Chunk;
        // Removing while enumerating a Dictionary is allowed.
        foreach (var coord in viewer.Seen.Keys)
        {
            if (viewer.Chunk.PosDistanceTo(coord) <= ChunkPacing.KeepRange) continue;
            viewer.Seen.Remove(coord);
            viewer.Unloaded.Add(coord);
        }
    }

    private void GroupByChunk()
    {
        if (_requestStarts.Length <= _chunkCount) _requestStarts = new i32[_chunks.Length + 1];
        var ends = _requestStarts.AsSpan(0, _chunkCount + 1);
        ends.Clear();
        var count = 0;
        foreach (var viewer in _viewers)
        {
            count += viewer.Due.Count;
            foreach (var (chunk, _) in viewer.Due) ends[chunk]++;
        }

        if (_requests.Length < count) _requests = new u64[count * 2];
        CountsToEnds(ends);
        for (var index = 0; index < _viewers.Count; index++)
        {
            foreach (var (chunk, seen) in _viewers[index].Due) _requests[--ends[chunk]] = (u64)seen << 32 | (u32)index;
        }
    }

    private void CollectDeliveries()
    {
        for (var chunk = 0; chunk < _chunkCount; chunk++)
        {
            var end = _requestStarts[chunk + 1];
            for (var first = _requestStarts[chunk]; first < end;)
            {
                var seen = (u32)(_requests[first] >> 32);
                var next = first + 1;
                while (next < end && (u32)(_requests[next] >> 32) == seen) next++;
                _deliveries.Add(new ChunkDelivery(_chunks[chunk].Coord, _chunks[chunk].Chunk, seen, first, next - first));
                first = next;
            }
        }
    }
}
