using System.Numerics;
using Engine.Interception;

namespace Engine.Client.Renderer.Shadows;

/// <summary>Answers whether any of many small spheres touches a given one, without looking at all of them.</summary>
[ExcludeFromInterception] // Holds every moving instance each frame.
internal sealed class SphereGrid
{
    private const f32 CellSize = 4;
    private const i32 CellBits = 21, MostCell = (1 << (CellBits - 1)) - 1;

    // Sorted by cell, x in the lowest bits, so the cells of a row along x follow each other.
    private u64[] _cells = [];
    private Vector4[] _spheres = [];
    private i32 _count;
    private f32 _largestRadius;
    private readonly List<Vector4> _large = []; // Larger than a cell. Few, so they are all looked at.

    /// <param name="spheres">Center and, in w, radius. Replaces those of the last call.</param>
    public void Fill(ReadOnlySpan<Vector4> spheres)
    {
        if (_cells.Length < spheres.Length)
        {
            var capacity = Math.Max(spheres.Length, _cells.Length * 2);
            (_cells, _spheres) = (new u64[capacity], new Vector4[capacity]);
        }

        (_count, _largestRadius) = (0, 0);
        _large.Clear();
        foreach (ref readonly var sphere in spheres)
        {
            if (sphere.W > CellSize)
            {
                _large.Add(sphere);
                continue;
            }

            _largestRadius = MathF.Max(_largestRadius, sphere.W);
            _cells[_count] = Key(Cell(sphere.X), Cell(sphere.Y), Cell(sphere.Z));
            _spheres[_count++] = sphere;
        }

        Array.Sort(_cells, _spheres, 0, _count);
    }

    /// <summary>Whether one of the spheres reaches into this one.</summary>
    public bool Touches(Vector3 center, f32 radius)
    {
        foreach (var sphere in _large)
            if (Touch(sphere, center, radius)) return true;
        if (_count == 0) return false;

        var reach = radius + _largestRadius;
        var (minX, maxX) = (Cell(center.X - reach), Cell(center.X + reach));
        var (minY, maxY) = (Cell(center.Y - reach), Cell(center.Y + reach));
        var (minZ, maxZ) = (Cell(center.Z - reach), Cell(center.Z + reach));
        if ((i64)(maxY - minY + 1) * (maxZ - minZ + 1) > _count) return AnyTouches(0, u64.MaxValue, center, radius);

        for (var z = minZ; z <= maxZ; z++)
        for (var y = minY; y <= maxY; y++)
            if (AnyTouches(FirstFrom(Key(minX, y, z)), Key(maxX, y, z), center, radius)) return true;
        return false;
    }

    private bool AnyTouches(i32 first, u64 lastCell, Vector3 center, f32 radius)
    {
        for (var i = first; i < _count && _cells[i] <= lastCell; i++)
            if (Touch(_spheres[i], center, radius)) return true;
        return false;
    }

    private static bool Touch(Vector4 sphere, Vector3 center, f32 radius)
    {
        var reach = radius + sphere.W;
        return Vector3.DistanceSquared(center, new Vector3(sphere.X, sphere.Y, sphere.Z)) < reach * reach;
    }

    /// <summary>The index of the first sphere in <paramref name="cell"/> or a later one.</summary>
    private i32 FirstFrom(u64 cell)
    {
        var (low, high) = (0, _count);
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (_cells[middle] < cell) low = middle + 1;
            else high = middle;
        }

        return low;
    }

    /// <summary>Everything far out shares the outermost cells.</summary>
    private static i32 Cell(f32 position) => (i32)Math.Clamp(MathF.Floor(position / CellSize), -MostCell, MostCell);

    private static u64 Key(i32 x, i32 y, i32 z) =>
        (u64)(u32)(z + MostCell) << (2 * CellBits) | (u64)(u32)(y + MostCell) << CellBits | (u32)(x + MostCell);
}
