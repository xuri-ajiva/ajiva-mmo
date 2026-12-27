namespace Engine.Common.Physics;

/// <summary>
/// What kind of thing a body is, for <see cref="CollisionMatrix"/>, volumes and rays. The engine knows the named ones;
/// the numbers from 8 to 31 are a game's own.
/// </summary>
public enum CollisionLayer : u8
{
    /// <summary>Things that move or can be moved, and whatever doesn't say what it is.</summary>
    Object = 0,

    /// <summary>The level's fixed geometry.</summary>
    World = 1,

    Player = 2,

    /// <summary>Broken pieces that nobody has to stumble over.</summary>
    Debris = 3,
}

/// <summary>A set of <see cref="CollisionLayer"/>s.</summary>
public readonly record struct LayerMask(u32 Bits)
{
    public static LayerMask All => new(u32.MaxValue);

    public static LayerMask Of(params ReadOnlySpan<CollisionLayer> layers)
    {
        var bits = 0u;
        foreach (var layer in layers) bits |= Bit(layer);
        return new LayerMask(bits);
    }

    public bool Contains(CollisionLayer layer) => (Bits & Bit(layer)) != 0;

    internal static u32 Bit(CollisionLayer layer) => 1u << ((i32)layer & 31);
}

/// <summary>Two layers whose bodies pass through each other.</summary>
public readonly record struct LayerPair(CollisionLayer A, CollisionLayer B);

/// <summary>
/// Which layers collide with which. Everything that simulates the same world must use the same one, so it comes with
/// the level.
/// </summary>
public sealed class CollisionMatrix
{
    public const i32 LayerCount = 32;

    /// <summary>Everything collides with everything.</summary>
    public static CollisionMatrix All { get; } = new([]);

    private readonly u32[] _collides = new u32[LayerCount];

    public CollisionMatrix(IEnumerable<LayerPair> ignored)
    {
        Array.Fill(_collides, u32.MaxValue);
        foreach (var (a, b) in ignored)
        {
            if ((i32)a >= LayerCount || (i32)b >= LayerCount)
                throw new ArgumentOutOfRangeException(nameof(ignored), $"There are only {LayerCount} layers, not {a} and {b}.");
            _collides[(i32)a] &= ~LayerMask.Bit(b);
            _collides[(i32)b] &= ~LayerMask.Bit(a);
        }
    }

    public bool Collides(CollisionLayer a, CollisionLayer b) => (_collides[(i32)a & 31] & LayerMask.Bit(b)) != 0;

    /// <summary>The layers that collide with <paramref name="layer"/>.</summary>
    public LayerMask With(CollisionLayer layer) => new(_collides[(i32)layer & 31]);

    public bool SameAs(CollisionMatrix other) => _collides.AsSpan().SequenceEqual(other._collides);
}
