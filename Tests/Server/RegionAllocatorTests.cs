using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Management;
using Xunit;

namespace Tests.Server;

public sealed class RegionAllocatorTests
{
    /// <summary>However workers come and go, no region stays empty while there is one for it, and none has two.</summary>
    [Fact]
    public void A_freed_region_goes_to_the_next_server_and_a_taken_one_to_nobody()
    {
        var regions = new RegionAllocator();
        var areas = new HyperAreaCoord[4];
        for (u16 i = 0; i < 4; i++) Assert.True(regions.TryAllocate(new ServerId((u16)(i + 1)), out areas[i]));
        foreach (var around in (ChunkCoord[])[new(0, 0, 0, 0), new(-1, 0, 0, 0), new(0, 0, -1, 0), new(-1, -1, -1, 0)])
            Assert.Single(areas, area => area.Contains(around));

        Assert.False(regions.TryAllocate(new ServerId(5), out _));
        regions.Release(new ServerId(5));
        Assert.False(regions.TryAllocate(new ServerId(5), out _));

        regions.Release(new ServerId(3));
        Assert.True(regions.TryAllocate(new ServerId(5), out var freed));
        Assert.Equal(areas[2], freed);
        Assert.False(regions.TryAllocate(new ServerId(6), out _));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 3)]
    [InlineData(4, 3)]
    public void Every_chunk_has_one_region(i32 columns, i32 rows)
    {
        const i32 extent = 10;
        var regions = new RegionAllocator(extent, columns, rows);
        var areas = new List<HyperAreaCoord>();
        while (regions.TryAllocate(new ServerId((u16)(areas.Count + 1)), out var area)) areas.Add(area);
        Assert.Equal(columns * rows, areas.Count);
        for (var x = -extent - 1; x <= extent; x++)
        for (var z = -extent - 1; z <= extent; z++)
        {
            var isInWorld = x is >= -extent and < extent && z is >= -extent and < extent;
            Assert.Equal(isInWorld ? 1 : 0, areas.Count(area => area.Contains(new ChunkCoord(x, 0, z, 0))));
        }
    }
}
