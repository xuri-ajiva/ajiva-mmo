using Engine.Common.Core.SpacialPartitioning;
using Engine.Interception;

namespace Engine.Server.GameServer.Visibility;

/// <summary>How far away a chunk is from a player in another.</summary>
public enum ViewShape : u8
{
    /// <summary>In steps from chunk to chunk along the axes (<see cref="ChunkCoord.PosDistanceTo"/>).</summary>
    Steps,

    /// <summary>
    /// The shortest way between the two chunks, so that whoever is within a range is certain to be seen, whatever part of
    /// their chunks they are in. For a world with a distance everybody must be seen at.
    /// </summary>
    Round,
}

/// <summary>Chunks up to <paramref name="Range"/> are sent every <paramref name="Interval"/> ticks.</summary>
/// <param name="Range">In chunks, measured by the <see cref="ViewShape"/>.</param>
/// <param name="Interval">A power of two, so that whoever gets a chunk less often gets it together with the others.</param>
public readonly record struct ViewRing(f32 Range, i32 Interval);

/// <summary>
/// What players are given of the world, and how often. A game that wants another view adds its own to the services.
/// </summary>
[ExcludeFromInterception]
public sealed record ViewSettings
{
    private readonly ViewRing[] _rings = [new(4, 1), new(8, 2), new(12, 4), new(16, 8)];

    public ViewShape Shape { get; init; } = ViewShape.Steps;

    /// <summary>From the nearest to the farthest, which is where the view ends.</summary>
    public IReadOnlyList<ViewRing> Rings
    {
        get => _rings;
        init
        {
            if (value.Count == 0 || value.Any(ring => ring.Range < 0 || !i32.IsPow2(ring.Interval)))
                throw new ArgumentException("A view needs rings, with intervals that are powers of two.", nameof(value));
            _rings = [.. value.OrderBy(ring => ring.Range)];
        }
    }

    /// <summary>
    /// How much farther away than the last ring a player keeps chunks it has, so that going to and fro across a border
    /// doesn't load them again.
    /// </summary>
    public f32 KeepMargin { get; init; } = 2;

    /// <summary>Chunks up to this distance are given to a player.</summary>
    public f32 LoadRange => _rings[^1].Range;

    public f32 KeepRange => LoadRange + KeepMargin;

    public i32 MaxInterval => _rings.Max(ring => ring.Interval);

    /// <summary>No chunk that is farther away than this along any axis is within <see cref="KeepRange"/>.</summary>
    public i32 Reach => (i32)MathF.Floor(KeepRange) + (Shape == ViewShape.Round ? 1 : 0);

    public f32 Distance(ChunkCoord from, ChunkCoord to)
    {
        if (Shape == ViewShape.Steps) return from.PosDistanceTo(to);
        var (x, y, z) = (Gap(from.X, to.X), Gap(from.Y, to.Y), Gap(from.Z, to.Z));
        return MathF.Sqrt(x * x + y * y + z * z);

        static f32 Gap(i32 a, i32 b) => i32.Max(i32.Abs(a - b) - 1, 0);
    }

    /// <summary>Ticks between two updates of a chunk.</summary>
    public i32 Interval(f32 distance)
    {
        foreach (var ring in _rings)
            if (distance <= ring.Range) return ring.Interval;
        return _rings[^1].Interval;
    }

    /// <summary>
    /// Whether a chunk is sent in the <paramref name="round"/>th plan to the players at <paramref name="distance"/>. Neighbouring
    /// chunks take turns, but all players of a ring get a chunk in the same tick, so it is serialized once for them.
    /// </summary>
    public bool IsDue(ChunkCoord chunk, f32 distance, u32 round) =>
        (round + (u32)(chunk.X + 3 * chunk.Z + 5 * chunk.Y) & (u32)Interval(distance) - 1) == 0;
}
