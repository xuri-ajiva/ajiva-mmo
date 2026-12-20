using System.Numerics;
using System.Runtime.InteropServices;
using Interception;

namespace Common.Physics;

/// <summary>Grid cells a body occupies; <see cref="Large"/> bodies are kept in a list instead.</summary>
internal readonly record struct GridRange(i32 MinX, i32 MinY, i32 MinZ, i32 MaxX, i32 MaxY, i32 MaxZ, bool Large, bool InGrid);

/// <summary>
/// Static and sleeping bodies, in a uniform hash grid. It only changes when a body is added, removed, falls asleep or
/// wakes, so the cost of maintaining it doesn't grow with the number of resting bodies per step.
/// </summary>
/// <remarks>
/// Bodies spanning more than <see cref="MaxCellsPerAxis"/> cells along an axis (the ground, a castle wall) go to a
/// separate list that every query checks, so one big body doesn't fill thousands of cells.
/// </remarks>
[ExcludeFromInterception]
internal sealed class RestingGrid(f32 cellSize)
{
    private const i32 MaxCellsPerAxis = 8;

    private readonly f32 _inverseCellSize = 1 / cellSize;
    private readonly Dictionary<(i32, i32, i32), List<i32>> _cells = [];
    private readonly List<i32> _large = [];
    private readonly Stack<List<i32>> _spareLists = new();

    // Per-body stamp of the last query that returned it, so a body in several cells is returned once.
    private i32[] _stamps = [];
    private i32 _stamp;

    public i32 LargeCount => _large.Count;

    public GridRange Add(i32 body, in Aabb bounds)
    {
        var min = Cell(bounds.Min);
        var max = Cell(bounds.Max);
        var large = max.X - min.X >= MaxCellsPerAxis || max.Y - min.Y >= MaxCellsPerAxis || max.Z - min.Z >= MaxCellsPerAxis;
        var range = new GridRange(min.X, min.Y, min.Z, max.X, max.Y, max.Z, large, true);
        if (large)
        {
            _large.Add(body);
            return range;
        }

        for (var x = min.X; x <= max.X; x++)
        for (var y = min.Y; y <= max.Y; y++)
        for (var z = min.Z; z <= max.Z; z++)
        {
            ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(_cells, (x, y, z), out _);
            list ??= _spareLists.TryPop(out var spare) ? spare : [];
            list.Add(body);
        }

        return range;
    }

    public void Remove(i32 body, in GridRange range)
    {
        if (!range.InGrid) return;
        if (range.Large)
        {
            _large.Remove(body);
            return;
        }

        for (var x = range.MinX; x <= range.MaxX; x++)
        for (var y = range.MinY; y <= range.MaxY; y++)
        for (var z = range.MinZ; z <= range.MaxZ; z++)
        {
            if (!_cells.TryGetValue((x, y, z), out var list)) continue;
            list.Remove(body);
            if (list.Count != 0) continue;
            _cells.Remove((x, y, z));
            _spareLists.Push(list);
        }
    }

    /// <summary>Adds every body whose cells or large-list entry may overlap <paramref name="bounds"/> to <paramref name="found"/>, once each.</summary>
    public void Query(in Aabb bounds, List<i32> found, i32 bodyCapacity)
    {
        if (_stamps.Length < bodyCapacity) Array.Resize(ref _stamps, Math.Max(bodyCapacity, _stamps.Length * 2));
        if (++_stamp == i32.MaxValue)
        {
            Array.Clear(_stamps);
            _stamp = 1;
        }

        foreach (var body in _large) Visit(body, found);

        var min = Cell(bounds.Min);
        var max = Cell(bounds.Max);
        var cellCount = (i64)(max.X - min.X + 1) * (max.Y - min.Y + 1) * (max.Z - min.Z + 1);
        if (cellCount > _cells.Count)
        {
            // A query bigger than the occupied cells (a very fast body): walking the occupied ones is cheaper.
            foreach (var (cell, list) in _cells)
            {
                if (cell.Item1 < min.X || cell.Item1 > max.X || cell.Item2 < min.Y || cell.Item2 > max.Y ||
                    cell.Item3 < min.Z || cell.Item3 > max.Z) continue;
                foreach (var body in list) Visit(body, found);
            }

            return;
        }

        for (var x = min.X; x <= max.X; x++)
        for (var y = min.Y; y <= max.Y; y++)
        for (var z = min.Z; z <= max.Z; z++)
        {
            if (!_cells.TryGetValue((x, y, z), out var list)) continue;
            foreach (var body in list) Visit(body, found);
        }
    }

    private void Visit(i32 body, List<i32> found)
    {
        if (_stamps[body] == _stamp) return;
        _stamps[body] = _stamp;
        found.Add(body);
    }

    private (i32 X, i32 Y, i32 Z) Cell(Vector3 p) =>
        ((i32)MathF.Floor(p.X * _inverseCellSize), (i32)MathF.Floor(p.Y * _inverseCellSize), (i32)MathF.Floor(p.Z * _inverseCellSize));
}
