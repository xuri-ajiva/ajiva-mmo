using System.Numerics;

namespace Tidepool;

/// <summary>
/// Where fish bite best, and so where the crowd is: a place that jumps every minute. It follows from the seed alone, so
/// every server knows it without being told.
/// </summary>
public sealed class HotspotPath
{
    public const i32 Ticks = 1200;
    public const f32 Radius = 200;

    private const f64 Margin = 500, Jump = 3000, Span = TideWorld.Size - 2 * Margin;
    private const i32 Tries = 1000;

    private readonly SplitMix _random;
    private readonly TerrainMap _map;
    private f64 _x, _y;

    public HotspotPath(u64 seed, TerrainMap map)
    {
        (_random, _map) = (new SplitMix(seed), map);
        for (var i = 0; i < Tries; i++)
        {
            (_x, _y) = (Margin + Span * _random.NextDouble(), Margin + Span * _random.NextDouble());
            if (map.AllowsHotspot(_x, _y)) return;
        }

        (_x, _y) = map.NearestForHotspot(_x, _y);
    }

    /// <summary>How often it has jumped.</summary>
    public u64 Period { get; private set; }

    public (f64 X, f64 Y) Exact => (_x, _y);
    public Vector2 At => new((f32)_x, (f32)_y);

    /// <summary>Goes on to where it is in a tick; not back.</summary>
    /// <returns>Whether it jumped.</returns>
    public bool Seek(u64 tick)
    {
        var jumped = false;
        while (Period < tick / Ticks)
        {
            Advance();
            jumped = true;
        }

        return jumped;
    }

    private void Advance()
    {
        Period++;
        var (x, y) = (_x, _y);
        for (var i = 0; i < Tries; i++)
        {
            var angle = Math.Tau * _random.NextDouble();
            (_x, _y) = (Reflect(x + Math.Cos(angle) * Jump), Reflect(y + Math.Sin(angle) * Jump));
            if (_map.AllowsHotspot(_x, _y)) return;
        }

        (_x, _y) = _map.NearestForHotspot(_x, _y);
    }

    /// <summary>Folds it back from the edges.</summary>
    private static f64 Reflect(f64 at)
    {
        var way = (at - Margin) % (2 * Span);
        if (way < 0) way += 2 * Span;
        return Margin + (way > Span ? 2 * Span - way : way);
    }
}
