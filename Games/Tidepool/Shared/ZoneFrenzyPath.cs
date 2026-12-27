using System.Numerics;

namespace Tidepool;

/// <summary>
/// The frenzies in deeper water: a minute long, with a few minutes in between. Like the <see cref="HotspotPath"/> they
/// follow from the seed alone.
/// </summary>
public sealed class ZoneFrenzyPath
{
    public const i32 Ticks = 1200;
    public const f32 Radius = 250;

    private readonly Zone _zone;
    private readonly SplitMix _random;
    private u64 _start;
    private Vector2 _at;

    public ZoneFrenzyPath(u64 seed, Zone zone)
    {
        (_zone, _random) = (zone, new SplitMix(seed ^ 0xA5A55A5ADEADBEEF * (u64)zone));
        _start = (u64)(600 + _random.Below(1200));
        Place();
    }

    /// <summary>The one that is on in a tick; null in between. Ask for ticks in order.</summary>
    public Frenzy? At(u64 tick)
    {
        while (tick >= _start + Ticks)
        {
            _start += (u64)(Ticks + 3000 + _random.Below(2400));
            Place();
        }

        return tick < _start ? null : new Frenzy(_zone, _at, Radius, _start + Ticks);
    }

    private void Place()
    {
        var y = 300 + _random.NextDouble() * 9400;
        var (from, to) = _zone == Zone.Nearshore ? (Coast.XAt(y) + 520, 4480.0) : (4520.0, 9700.0);
        _at = new Vector2((f32)(from + _random.NextDouble() * (to - from)), (f32)y);
    }
}
