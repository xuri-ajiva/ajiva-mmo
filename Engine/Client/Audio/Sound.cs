namespace Engine.Client.Audio;

/// <summary>How far a sound in the world carries.</summary>
/// <param name="Near">Up to this distance it is at full volume; from there its volume goes down with 1/distance.</param>
/// <param name="Far">From this distance on it can't be heard.</param>
public readonly record struct SoundRange(f32 Near, f32 Far)
{
    public static SoundRange Default { get; } = new(2, 100);
}

/// <summary>A short sound that is decoded and in memory. It never changes, so any number of voices can play it.</summary>
public sealed class Sound
{
    /// <param name="right">Null for a mono sound. The arrays belong to the sound from here on.</param>
    public Sound(string name, i32 sampleRate, f32[] left, f32[]? right = null, SoundRange? range = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (left.Length == 0) throw new ArgumentException($"Sound {name} is empty.", nameof(left));
        if (right is not null && right.Length != left.Length)
            throw new ArgumentException($"The channels of sound {name} differ in length.", nameof(right));

        Name = name;
        SampleRate = sampleRate;
        Range = range ?? SoundRange.Default;
        if (!(Range.Near > 0 && Range.Far > Range.Near))
            throw new ArgumentOutOfRangeException(nameof(range), Range, "Near has to be above 0 and below Far.");

        Left = left;
        Right = right ?? left;
        Mono = right is null ? left : [.. left.Zip(right, (l, r) => (l + r) / 2)];
    }

    public string Name { get; }
    public i32 SampleRate { get; }
    public SoundRange Range { get; }
    public i32 Frames => Left.Length;
    public bool IsStereo => Left != Right;
    public TimeSpan Duration => TimeSpan.FromSeconds((f64)Frames / SampleRate);

    internal f32[] Left { get; }
    internal f32[] Right { get; }

    /// <summary>What is played for a sound in the world, which comes from one point.</summary>
    internal f32[] Mono { get; }
}
