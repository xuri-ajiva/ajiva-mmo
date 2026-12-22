using Common.SpacialPartitioning;
using Server.Common.Management;
using Xunit;

namespace Server.Tests;

public sealed class QuadrantAllocatorTests
{
    /// <summary>However workers come and go, no region stays empty while there is one for it, and none has two.</summary>
    [Fact]
    public void A_freed_region_goes_to_the_next_server_and_a_taken_one_to_nobody()
    {
        var regions = new QuadrantAllocator();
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
}
