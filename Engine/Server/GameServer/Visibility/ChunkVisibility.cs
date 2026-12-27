using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using Engine.Interception;

namespace Engine.Server.GameServer.Visibility;

/// <summary>One chunk for the players that have the same version of it.</summary>
/// <param name="Seen">That version, or <see cref="ChunkUpdate.NothingSeen"/>.</param>
/// <param name="Viewers">How many players get it.</param>
public readonly record struct ChunkDelivery(ChunkCoord Coord, SpatialChunk Chunk, u32 Seen, i32 Viewers);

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

    private readonly ViewSettings _view;
    private readonly Action<i32> _findDue;
    private readonly Action<i32> _sortRequests;
    private readonly Action<i32> _findDeliveries;

    private readonly Dictionary<ChunkCoord, i32> _regionOf = [];
    private readonly List<i32> _regionStarts = [];
    private readonly List<(i32 Region, ChunkCoord Coord, SpatialChunk Chunk)> _unordered = [];
    private (ChunkCoord Coord, SpatialChunk Chunk)[] _chunks = [];
    private i32 _chunkCount;

    private IReadOnlyList<ChunkViewer> _viewers = [];

    /// <summary>Counts plans for <see cref="ViewSettings.IsDue"/>. Not the server's tick: a late server skips some of those.</summary>
    private u32 _round;

    private u32 _version;

    /// <summary>Per chunk the versions its viewers have, sorted to find the different ones.</summary>
    private u32[] _requests = [];

    /// <summary>Where each chunk's part of <see cref="_requests"/> starts, and one more for the end.</summary>
    private i32[] _requestStarts = [];

    private readonly List<ChunkDelivery> _deliveries = [];

    /// <summary>The first of each chunk's <see cref="_deliveries"/>.</summary>
    private i32[] _firstDelivery = [];

    public ChunkVisibility(ViewSettings? view = null)
    {
        _view = view ?? new ViewSettings();
        _findDue = FindDue;
        _sortRequests = chunk => _requests.AsSpan(_requestStarts[chunk].._requestStarts[chunk + 1]).Sort();
        _findDeliveries = FindDeliveries;
    }

    /// <summary>The last plan.</summary>
    public IReadOnlyList<ChunkDelivery> Deliveries => _deliveries;

    /// <summary>
    /// Fills <see cref="Deliveries"/> and each viewer's <see cref="ChunkViewer.Deliveries"/> and
    /// <see cref="ChunkViewer.Unloaded"/>, and notes in <see cref="ChunkViewer.Seen"/> that the viewers have what is
    /// planned: the caller must send all of it.
    /// </summary>
    /// <param name="grid">Must not change until the plan is sent.</param>
    /// <param name="version">The version the grid covers; see <see cref="NServerEcs.UpdateGrid"/>.</param>
    /// <param name="owned">
    /// The chunks this server owns. Others are never sent: an entity that left for one is the next owner's to send (a
    /// handover), and a client takes a chunk from whoever sends it, so two servers sending one chunk mix their members.
    /// </param>
    public void Plan(SpacialGrid grid, IReadOnlyList<ChunkViewer> viewers, u32 version, HyperAreaCoord? owned = null)
    {
        _deliveries.Clear();
        _round++;
        if (viewers.Count == 0) return;
        (_viewers, _version) = (viewers, version);
        IndexChunks(grid, owned);
        LoopThreads.Shared.For(viewers.Count, _findDue);
        GroupByChunk();
        LoopThreads.Shared.For(_chunkCount, _sortRequests);
        CollectDeliveries();
        LoopThreads.Shared.For(viewers.Count, _findDeliveries);
        _viewers = [];
    }

    /// <summary>Orders the chunks by region.</summary>
    private void IndexChunks(SpacialGrid grid, HyperAreaCoord? owned)
    {
        _regionOf.Clear();
        _regionStarts.Clear();
        _unordered.Clear();
        foreach (var (coord, chunk) in grid.Chunks)
        {
            if (owned is { } area && !area.Contains(coord)) continue;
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
        var reach = _view.Reach;
        var min = Region(new ChunkCoord(at.X - reach, at.Y - reach, at.Z - reach, 0));
        var max = Region(new ChunkCoord(at.X + reach, at.Y + reach, at.Z + reach, 0));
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
            var distance = _view.Distance(viewer.Chunk, entry.Coord);
            if (distance > _view.KeepRange || !_view.IsDue(entry.Coord, distance, _round)) continue;

            ref var known = ref CollectionsMarshal.GetValueRefOrNullRef(viewer.Seen, entry.Coord);
            if (Unsafe.IsNullRef(ref known))
            {
                if (distance > _view.LoadRange || entry.Chunk.Entities.IsEmpty) continue;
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

    private void DropFarChunks(ChunkViewer viewer)
    {
        viewer.CheckedAt = viewer.Chunk;
        // Removing while enumerating a Dictionary is allowed.
        foreach (var coord in viewer.Seen.Keys)
        {
            if (_view.Distance(viewer.Chunk, coord) <= _view.KeepRange) continue;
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

        if (_requests.Length < count) _requests = new u32[count * 2];
        CountsToEnds(ends);
        foreach (var viewer in _viewers)
        {
            foreach (var (chunk, seen) in viewer.Due) _requests[--ends[chunk]] = seen;
        }
    }

    private void CollectDeliveries()
    {
        if (_firstDelivery.Length < _chunkCount) _firstDelivery = new i32[_chunks.Length];
        for (var chunk = 0; chunk < _chunkCount; chunk++)
        {
            _firstDelivery[chunk] = _deliveries.Count;
            var versions = _requests.AsSpan(_requestStarts[chunk].._requestStarts[chunk + 1]);
            while (!versions.IsEmpty)
            {
                var same = versions.IndexOfAnyExcept(versions[0]);
                if (same < 0) same = versions.Length;
                _deliveries.Add(new ChunkDelivery(_chunks[chunk].Coord, _chunks[chunk].Chunk, versions[0], same));
                versions = versions[same..];
            }
        }
    }

    private void FindDeliveries(i32 index)
    {
        var viewer = _viewers[index];
        viewer.Deliveries.Clear();
        foreach (var (chunk, seen) in viewer.Due)
        {
            // Few, as most viewers of a chunk have the same version.
            var delivery = _firstDelivery[chunk];
            while (_deliveries[delivery].Seen != seen) delivery++;
            viewer.Deliveries.Add(delivery);
        }
    }
}
