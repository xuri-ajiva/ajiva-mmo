using Common.SpacialPartitioning;
using Interception;

namespace Server.Visibility;

/// <summary>How often a player gets a chunk: every tick when it is near, every 8th when it is far.</summary>
[ExcludeFromInterception]
public static class ChunkPacing
{
    /// <summary>Chunks up to this distance (<see cref="ChunkCoord.PosDistanceTo"/>) are given to a player.</summary>
    public const i32 LoadRange = 16;

    /// <summary>A player keeps chunks up to here, so walking to and fro across a border doesn't load them again.</summary>
    public const i32 KeepRange = LoadRange + 2;

    public const i32 MaxInterval = 8;

    private const i32 RingWidth = 4;

    /// <summary>Ticks between two updates: 1 up to distance 4, 2 up to 8, 4 up to 12, then 8.</summary>
    public static i32 Interval(i32 distance) =>
        i32.Min(1 << i32.Min((i32.Max(distance, 1) - 1) / RingWidth, 30), MaxInterval);

    /// <summary>
    /// Whether a chunk is sent in the <paramref name="round"/>th plan to the players at <paramref name="distance"/>. Neighbouring
    /// chunks take turns, but all players of a ring get a chunk in the same tick, so it is serialized once for them.
    /// </summary>
    public static bool IsDue(ChunkCoord chunk, i32 distance, u32 round) =>
        (round + (u32)(chunk.X + 3 * chunk.Z + 5 * chunk.Y) & (u32)Interval(distance) - 1) == 0;
}
