using Engine.Client.Renderer.Resources;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class RangeAllocatorTests
{
    private static uint Take(RangeAllocator ranges, uint count)
    {
        Assert.True(ranges.TryAllocate(count, out var offset));
        return offset;
    }

    [Fact]
    public void Ranges_follow_each_other_until_full()
    {
        var ranges = new RangeAllocator(10);
        Assert.Equal(0u, Take(ranges, 4));
        Assert.Equal(4u, Take(ranges, 6));
        Assert.False(ranges.TryAllocate(1, out _));
        Assert.Equal(10u, ranges.Used);
    }

    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(0, 2, 1)]
    [InlineData(1, 0, 2)]
    [InlineData(2, 1, 0)]
    public void Freed_neighbours_merge_in_any_order(int first, int second, int third)
    {
        var ranges = new RangeAllocator(9);
        uint[] offsets = [Take(ranges, 2), Take(ranges, 3), Take(ranges, 4)];
        uint[] counts = [2, 3, 4];
        foreach (var i in (int[])[first, second, third]) ranges.Free(offsets[i], counts[i]);

        Assert.Equal(0u, ranges.Used);
        Assert.Equal(0u, Take(ranges, 9));
    }

    [Fact]
    public void A_hole_is_reused_when_it_fits()
    {
        var ranges = new RangeAllocator(10);
        Take(ranges, 3);
        var hole = Take(ranges, 3);
        Take(ranges, 2);
        ranges.Free(hole, 3);

        Assert.Equal(hole, Take(ranges, 2));
        Assert.Equal(hole + 2, Take(ranges, 1));
        Assert.Equal(8u, Take(ranges, 2));
    }

    [Fact]
    public void Growing_extends_the_free_end()
    {
        var ranges = new RangeAllocator(4);
        Take(ranges, 2);
        ranges.Grow(8);

        Assert.Equal(8u, ranges.Capacity);
        Assert.Equal(2u, Take(ranges, 6));
    }

    [Fact]
    public void Freeing_twice_throws()
    {
        var ranges = new RangeAllocator(8);
        var offset = Take(ranges, 4);
        ranges.Free(offset, 4);
        Assert.Throws<InvalidOperationException>(() => ranges.Free(offset, 4));
    }

    [Fact]
    public void Random_use_never_overlaps_and_returns_everything()
    {
        var random = new Random(7);
        var ranges = new RangeAllocator(1000);
        var owners = new bool[4000];
        var live = new List<(uint Offset, uint Count)>();
        for (var step = 0; step < 5000; step++)
        {
            if (live.Count > 0 && random.Next(2) == 0)
            {
                var index = random.Next(live.Count);
                var (offset, count) = live[index];
                live.RemoveAt(index);
                ranges.Free(offset, count);
                for (var i = offset; i < offset + count; i++) owners[i] = false;
                continue;
            }

            var wanted = (uint)random.Next(1, 60);
            if (!ranges.TryAllocate(wanted, out var start))
            {
                if (ranges.Capacity < 4000) ranges.Grow(ranges.Capacity + 100);
                continue;
            }

            Assert.True(start + wanted <= ranges.Capacity);
            for (var i = start; i < start + wanted; i++)
            {
                Assert.False(owners[i]);
                owners[i] = true;
            }

            live.Add((start, wanted));
        }

        foreach (var (offset, count) in live) ranges.Free(offset, count);
        Assert.Equal(0u, ranges.Used);
        Assert.Equal(0u, Take(ranges, ranges.Capacity));
    }
}
