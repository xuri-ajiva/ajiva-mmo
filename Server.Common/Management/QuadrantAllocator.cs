using Common.SpacialPartitioning;

namespace Server.Common.Management;

/// <summary>
/// Splits the world into four regions that meet at the origin, over its full height, and gives each to one server. A
/// region without an owner is a hole in the world, and one with two has everything twice, so a server that comes when
/// all are taken gets none until another one leaves.
/// </summary>
/// <remarks>Not thread safe.</remarks>
public sealed class QuadrantAllocator
{
    /// <summary>In chunks, from the origin.</summary>
    private const i32 Extent = 100;

    private static readonly ChunkCoord[] Corners =
    [
        new(0, -Extent, 0, 0), new(-Extent, -Extent, 0, 0), new(-Extent, -Extent, -Extent, 0), new(0, -Extent, -Extent, 0),
    ];

    private readonly ServerId?[] _owners = new ServerId?[Corners.Length];

    /// <summary>Gives <paramref name="server"/> a region nobody has.</summary>
    /// <returns>False if all are taken.</returns>
    public bool TryAllocate(ServerId server, out HyperAreaCoord area)
    {
        var free = Array.IndexOf(_owners, null);
        if (free < 0)
        {
            area = default;
            return false;
        }

        _owners[free] = server;
        area = new HyperAreaCoord(Corners[free], new ChunkExtent(Extent, Extent * 2, Extent, 1));
        return true;
    }

    /// <summary>Takes back what <paramref name="server"/> has, if anything.</summary>
    public void Release(ServerId server)
    {
        for (var i = 0; i < _owners.Length; i++)
            if (_owners[i] == server) _owners[i] = null;
    }
}
