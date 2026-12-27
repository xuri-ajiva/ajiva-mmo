namespace Engine.Client.Audio;

/// <summary>Sounds made in code, to have something to hear before there are recorded ones. They are always the same.</summary>
public static class TestSounds
{
    private const i32 SampleRate = 48000;

    /// <summary>A gunshot. Weapons can share it with different pitches: 1.4 for a pistol, 0.7 for a sniper rifle.</summary>
    public static Sound Shot => field ??= new Sound("Shot", SampleRate, MakeShot(), range: new SoundRange(5, 250));

    /// <summary>A short, bright tick for a target that was hit.</summary>
    public static Sound Hit => field ??= new Sound("Hit", SampleRate, MakeHit(), range: new SoundRange(8, 120));

    /// <summary>Glass that shatters, for a target that breaks.</summary>
    public static Sound Break => field ??= new Sound("Break", SampleRate, MakeBreak(), range: new SoundRange(5, 150));

    /// <summary>A humming beam that repeats without a seam.</summary>
    public static Sound Beam => field ??= new Sound("Beam", SampleRate, MakeBeam(), range: new SoundRange(2, 60));

    private static f32[] MakeShot()
    {
        var random = new Random(1);
        var filtered = 0.0;
        var phase = 0.0;
        return Make(0.4, 0.9f, t =>
        {
            // The bang loses its high frequencies first; below it a thump falls in pitch.
            var opening = 0.05 + 0.85 * Math.Exp(-t / 0.02);
            filtered += opening * (random.NextDouble() * 2 - 1 - filtered);
            phase += (45 + 140 * Math.Exp(-t / 0.03)) / SampleRate;
            return filtered * Math.Exp(-t / 0.06) * 1.6 + Math.Sin(Math.Tau * phase) * Math.Exp(-t / 0.09);
        });
    }

    private static f32[] MakeHit() => Make(0.15, 0.7f, t =>
        (Math.Sin(Math.Tau * 1900 * t) + 0.5 * Math.Sin(Math.Tau * 2870 * t)) * Math.Exp(-t / 0.025)
        * Math.Min(1, t / 0.0005));

    private static f32[] MakeBreak()
    {
        var random = new Random(3);
        var shards = Enumerable.Range(0, 40).Select(_ => (
            Start: 0.35 * Math.Pow(random.NextDouble(), 2),
            Frequency: 1800 + 6000 * random.NextDouble(),
            Decay: 0.015 + 0.06 * random.NextDouble(),
            Volume: 0.3 + 0.7 * random.NextDouble())).ToArray();
        return Make(0.8, 0.8f, t =>
        {
            var sum = (random.NextDouble() * 2 - 1) * Math.Exp(-t / 0.03) * 3;
            foreach (var shard in shards)
                if (t >= shard.Start)
                    sum += shard.Volume * Math.Sin(Math.Tau * shard.Frequency * (t - shard.Start))
                        * Math.Exp(-(t - shard.Start) / shard.Decay);
            return sum;
        });
    }

    private static f32[] MakeBeam()
    {
        // Only whole frequencies in one second, so the end leads back to the start.
        var random = new Random(4);
        var hiss = Enumerable.Range(0, 60)
            .Select(_ => (Frequency: random.Next(2000, 5000), Phase: random.NextDouble())).ToArray();
        var samples = new f32[SampleRate];
        for (var i = 0; i < samples.Length; i++)
        {
            var t = (f64)i / SampleRate;
            var sum = 0.0;
            for (var harmonic = 1; harmonic <= 12; harmonic++)
                sum += (Math.Sin(Math.Tau * 110 * harmonic * t) + Math.Sin(Math.Tau * 113 * harmonic * t)) / harmonic;
            foreach (var (frequency, phase) in hiss) sum += 0.05 * Math.Sin(Math.Tau * (frequency * t + phase));
            samples[i] = (f32)sum;
        }

        return Normalize(samples, 0.5f);
    }

    private static f32[] Make(f64 seconds, f32 peak, Func<f64, f64> sampleAt)
    {
        var samples = new f32[(i32)(seconds * SampleRate)];
        for (var i = 0; i < samples.Length; i++)
        {
            var toEnd = (f64)(samples.Length - i) / samples.Length;
            samples[i] = (f32)(sampleAt((f64)i / SampleRate) * Math.Min(1, toEnd * 10));
        }

        return Normalize(samples, peak);
    }

    private static f32[] Normalize(f32[] samples, f32 peak)
    {
        var highest = samples.Max(MathF.Abs);
        for (var i = 0; i < samples.Length; i++) samples[i] *= peak / highest;
        return samples;
    }
}
