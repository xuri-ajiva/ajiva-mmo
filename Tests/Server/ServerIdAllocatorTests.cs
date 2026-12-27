using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Management;
using Xunit;

namespace Tests.Server;

public sealed class ServerIdAllocatorTests
{
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);

    private readonly ManualClock _clock = new();
    private readonly ServerIdAllocator _ids;

    public ServerIdAllocatorTests() => _ids = new ServerIdAllocator(_clock, Cooldown);

    [Fact]
    public void Ids_increase_and_a_released_one_is_not_handed_out_again_right_away()
    {
        var first = _ids.Allocate();
        Assert.Equal(new ServerId(1), first);
        Assert.Equal(new ServerId(2), _ids.Allocate());

        _ids.Release(first);
        Assert.Equal(new ServerId(3), _ids.Allocate());
    }

    [Fact]
    public void After_wrapping_ids_in_use_and_cooling_down_are_skipped_and_0_is_never_handed_out()
    {
        var kept = _ids.Allocate(); // 1 stays in use
        var released = _ids.Allocate(); // 2 is released a minute after the others
        for (var i = 3; i <= u16.MaxValue; i++)
            _ids.Release(_ids.Allocate());
        _clock.Advance(TimeSpan.FromMinutes(1));
        _ids.Release(released);
        _clock.Advance(Cooldown - TimeSpan.FromMinutes(1) - TimeSpan.FromSeconds(1));

        Assert.Throws<InvalidOperationException>(() => _ids.Allocate());

        _clock.Advance(TimeSpan.FromSeconds(2));
        var next = _ids.Allocate();
        Assert.NotEqual(ServerId.Invalid, next);
        Assert.NotEqual(kept, next);
        Assert.Equal(new ServerId(3), next);
    }

    [Fact]
    public void A_released_id_comes_back_once_its_cooldown_is_over()
    {
        for (var i = 1; i <= u16.MaxValue; i++)
            _ids.Allocate();
        _ids.Release(new ServerId(7));

        Assert.Throws<InvalidOperationException>(() => _ids.Allocate());
        _clock.Advance(Cooldown);
        Assert.Equal(new ServerId(7), _ids.Allocate());
    }

    private sealed class ManualClock : TimeProvider
    {
        private i64 _ticks;

        public override i64 TimestampFrequency => TimeSpan.TicksPerSecond;
        public override i64 GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
