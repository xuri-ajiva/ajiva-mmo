using System.Buffers;
using Engine.Common.Core.Networking.Link;
using Xunit;

namespace Tests.Common.Networking;

public sealed class LinkSegmentPoolTests
{
    private readonly LinkSegmentPool _pool = new(1024);

    [Fact]
    public void Returned_buffers_are_used_again_and_never_shared()
    {
        var first = Enumerable.Range(0, 2000).Select(_ => _pool.Rent()).ToArray();
        Assert.All(first, segment => Assert.Equal(1024, segment.Memory.Length));
        Parallel.ForEach(first, segment => segment.Dispose());
        var second = Enumerable.Range(0, 2000).Select(_ => _pool.Rent(1024)).ToArray();

        Assert.Equal(first.ToHashSet(), second.ToHashSet());
    }

    [Fact]
    public void Returning_twice_counts_once()
    {
        var segment = _pool.Rent();
        segment.Dispose();
        segment.Dispose();
        Assert.NotSame(_pool.Rent(), _pool.Rent());
    }

    [Fact]
    public void Bigger_buffers_are_refused() => Assert.Throws<ArgumentOutOfRangeException>(() => _pool.Rent(1025));
}
