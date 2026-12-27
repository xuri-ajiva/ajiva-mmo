namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// Random numbers that are the same for a seed in every process, on every platform and with every .NET version
/// (SplitMix64). Not for secrets.
/// </summary>
public sealed class GeneratorRandom(u64 seed)
{
    private const u64 Step = 0x9E3779B97F4A7C15;

    private readonly u64 _seed = seed;
    private u64 _state = seed;

    /// <summary>Another seed made of two, such as a world's and a place's in it.</summary>
    public static u64 Mix(u64 seed, u64 with) => Scramble(Scramble(seed + Step) ^ with);

    /// <summary>
    /// Numbers of their own for a part of the work. They don't depend on how many were drawn here before, so a change
    /// to one part leaves the others as they are.
    /// </summary>
    public GeneratorRandom Fork(u64 part) => new(Mix(_seed, part));

    public u64 Next() => Scramble(_state += Step);

    /// <summary>From 0 to <paramref name="count"/> - 1.</summary>
    public i32 Below(i32 count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return (i32)Math.BigMul(Next(), (u64)count, out _);
    }

    /// <summary>From <paramref name="min"/> to <paramref name="max"/>, both included.</summary>
    public i32 Between(i32 min, i32 max) => min + Below(max - min + 1);

    /// <summary>From 0 to just below 1.</summary>
    public f32 Fraction() => (Next() >> 40) * (1f / (1 << 24));

    public f32 Between(f32 min, f32 max) => min + (max - min) * Fraction();

    public bool Chance(f32 probability) => Fraction() < probability;

    public T Pick<T>(IReadOnlyList<T> items) => items[Below(items.Count)];

    private static u64 Scramble(u64 value)
    {
        value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9;
        value = (value ^ (value >> 27)) * 0x94D049BB133111EB;
        return value ^ (value >> 31);
    }
}
