using System.Numerics;

namespace Tidepool;

/// <summary>
/// The size and pace of the world, from the MMO server challenge. Rules count in its units on a plane, x from the land out
/// to sea; the engine has metres, and the plane's y is its z. Nothing but <see cref="ToWorld"/> and
/// <see cref="FromWorld"/> knows how they relate.
/// </summary>
public static class TideWorld
{
    /// <summary>The side of the world.</summary>
    public const f32 Size = 10_000;

    public const i32 TickRate = 20;

    /// <summary>How far a player moves in a tick.</summary>
    public const f32 Step = 5;

    /// <summary>Everyone up to here is seen, and those up to <see cref="NearRange"/> in every tick.</summary>
    public const f32 ViewRange = 150, NearRange = 50;

    /// <summary>Ticks between two updates of those farther away than <see cref="NearRange"/>.</summary>
    public const i32 FarInterval = 4;

    /// <summary>Metres per unit.</summary>
    public const f32 Scale = 0.25f;

    /// <summary>The middle of the world is at the origin, where servers' regions meet.</summary>
    public static Vector3 ToWorld(Vector2 at, f32 height = 0) =>
        new((at.X - Size / 2) * Scale, height, (at.Y - Size / 2) * Scale);

    public static Vector2 FromWorld(Vector3 at) => new Vector2(at.X, at.Z) / Scale + new Vector2(Size / 2);

    /// <summary>In metres per second, for a way in units per tick.</summary>
    public static Vector3 VelocityOf(Vector2 step) => new Vector3(step.X, 0, step.Y) * (Scale * TickRate);
}
