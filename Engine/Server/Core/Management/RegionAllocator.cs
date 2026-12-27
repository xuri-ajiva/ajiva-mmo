using Engine.Common.Core.SpacialPartitioning;

namespace Engine.Server.Core.Management;

/// <summary>
/// Splits the world into <paramref name="columns"/> along x and <paramref name="rows"/> along z, over its full height,
/// and gives each part to one server. A region without an owner is a hole in the world, and one with two has everything
/// twice, so a server that comes when all are taken gets none until another one leaves.
/// </summary>
/// <param name="extent">How far the world goes from the origin in every direction, in chunks.</param>
/// <remarks>Not thread safe.</remarks>
public sealed class RegionAllocator(i32 extent = RegionAllocator.DefaultExtent, i32 columns = 2, i32 rows = 2)
{
    public const i32 DefaultExtent = 100;

    private readonly HyperAreaCoord[] _regions = Split(extent, columns, rows);
    private readonly ServerId?[] _owners = new ServerId?[columns * rows];

    /// <summary>Gives <paramref name="server"/> a region nobody has; the first is the one with the highest x and z.</summary>
    /// <returns>False if all are taken.</returns>
    public bool TryAllocate(ServerId server, out HyperAreaCoord area)
    {
        var free = Array.IndexOf(_owners, null);
        area = free < 0 ? default : _regions[free];
        if (free < 0) return false;
        _owners[free] = server;
        return true;
    }

    /// <summary>Takes back what <paramref name="server"/> has, if anything.</summary>
    public void Release(ServerId server)
    {
        for (var i = 0; i < _owners.Length; i++)
            if (_owners[i] == server) _owners[i] = null;
    }

    private static HyperAreaCoord[] Split(i32 extent, i32 columns, i32 rows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfLessThan(extent * 2, Math.Max(columns, rows), nameof(extent));
        var regions = new List<HyperAreaCoord>();
        for (var row = rows - 1; row >= 0; row--)
        for (var column = columns - 1; column >= 0; column--)
        {
            var (minX, maxX) = (Border(column, columns), Border(column + 1, columns));
            var (minZ, maxZ) = (Border(row, rows), Border(row + 1, rows));
            regions.Add(new HyperAreaCoord(new ChunkCoord(minX, -extent, minZ, 0),
                new ChunkExtent((u32)(maxX - minX), (u32)extent * 2, (u32)(maxZ - minZ), 1)));
        }

        return [.. regions];

        i32 Border(i32 index, i32 count) => (i32)((i64)extent * 2 * index / count) - extent;
    }
}
