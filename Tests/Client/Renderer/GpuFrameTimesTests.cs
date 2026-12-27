using Engine.Client.Renderer.Profiling;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class GpuFrameTimesTests
{
    private const ulong Ms = 1_000_000;

    [Fact]
    public void Waiting_counts_between_passes_and_not_in_them()
    {
        var times = GpuFrameTimes.From(["A", "B"], [5 * Ms, 6 * Ms, 10 * Ms, 12 * Ms]);

        Assert.Equal([("A", 1), ("B", 2)], times.Passes);
        Assert.Equal(4, times.BetweenPasses);
        Assert.Equal(7, times.Frame);
    }

    [Fact]
    public void Passes_with_the_same_label_are_summed()
    {
        var times = GpuFrameTimes.From(["A", "B", "A"], [0, 1 * Ms, 1 * Ms, 2 * Ms, 2 * Ms, 5 * Ms]);

        Assert.Equal([("A", 4), ("B", 1)], times.Passes);
        Assert.Equal(0, times.BetweenPasses);
    }

    [Fact]
    public void Overlapping_passes_cover_their_shared_time_once()
    {
        // B starts inside A; C lies entirely inside B.
        var times = GpuFrameTimes.From(["A", "B", "C", "D"],
            [0, 4 * Ms, 2 * Ms, 8 * Ms, 5 * Ms, 6 * Ms, 9 * Ms, 10 * Ms]);

        Assert.Equal(1, times.BetweenPasses);
        Assert.Equal(10, times.Frame);
    }

    [Fact]
    public void A_pass_that_ends_before_it_begins_takes_no_time()
    {
        var times = GpuFrameTimes.From(["A", "B"], [2 * Ms, 1 * Ms, 3 * Ms, 4 * Ms]);

        Assert.Equal([("A", 0), ("B", 1)], times.Passes);
        Assert.Equal(1, times.BetweenPasses);
        Assert.Equal(2, times.Frame);
    }

    [Fact]
    public void A_frame_without_passes_is_empty()
    {
        var times = GpuFrameTimes.From([], []);

        Assert.Empty(times.Passes);
        Assert.Equal(0, times.Frame);
    }
}
