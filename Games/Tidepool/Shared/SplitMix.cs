namespace Tidepool;

/// <summary>splitmix64: everyone who knows the seed draws the same numbers.</summary>
public sealed class SplitMix(u64 seed)
{
    private u64 _state = seed;

    public u64 Next()
    {
        _state += 0x9E3779B97F4A7C15;
        var z = _state;
        z = (z ^ z >> 30) * 0xBF58476D1CE4E5B9;
        z = (z ^ z >> 27) * 0x94D049BB133111EB;
        return z ^ z >> 31;
    }

    /// <summary>From 0 up to, but not, 1.</summary>
    public f64 NextDouble() => (Next() >> 11) * (1.0 / (1UL << 53));

    /// <summary>From 0 up to, but not, <paramref name="count"/>.</summary>
    public i32 Below(i32 count) => (i32)((Next() >> 32) * (u64)count >> 32);
}
