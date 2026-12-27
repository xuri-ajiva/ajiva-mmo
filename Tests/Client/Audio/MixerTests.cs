using Engine.Client.Audio;
using System.Numerics;
using Engine.Client.Audio.Device;
using Xunit;

namespace Tests.Client.Audio;

public sealed class MixerTests : IDisposable
{
    private const i32 Rate = 48000;

    /// <summary>The most frames that are mixed with the same volumes.</summary>
    private const i32 Block = 256;

    /// <summary>Loud enough to measure, quiet enough for the limiter to leave it alone.</summary>
    private const f32 Level = 0.25f;

    private static readonly SoundRange Range = new(2, 100);

    private NativeMixer _mixer = new(64);

    public void Dispose() => _mixer.Dispose();

    [Fact]
    public void SoundWithoutPlaceIsPlayedUnchangedFromItsFirstSample()
    {
        var samples = Ramp(1000);
        _mixer.TryAddSound(0, new Sound("ramp", Rate, samples));
        Play(0, null);

        var (left, right) = Mix(1500);

        Assert.Equal(samples, left[..1000]);
        Assert.Equal(samples, right[..1000]);
        Assert.All(left[1000..], sample => Assert.Equal(0, sample));
        Assert.Equal(0u, _mixer.Stats.Tracked);
    }

    [Fact]
    public void StereoSoundKeepsItsSidesUnlessItIsInTheWorld()
    {
        _mixer.TryAddSound(0, new Sound("stereo", Rate, Constant(Block, 0.2f), Constant(Block, 0.4f), Range));

        Play(0, null);
        var (left, right) = Mix(Block);
        Assert.Equal((0.2f, 0.4f), (left[100], right[100]));

        Play(0, new Vector3(0, 0, -1));
        (left, right) = Mix(Block);
        Assert.Equal(0.3f, left[100], 1e-5f);
        Assert.Equal(0.3f, right[100], 1e-5f);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    [InlineData(4, 0.5 * (1 - 2.0 / 98 * (2.0 / 98)))]
    [InlineData(51, 2.0 / 51 * 0.75)]
    [InlineData(99.9, 0.00004)]
    public void VolumeGoesDownWithDistance(f64 distance, f64 expected)
    {
        AddConstant();
        Play(0, new Vector3(0, 0, -(f32)distance));

        var (left, right) = Mix(Block);

        Assert.Equal(expected * Level, left[^1], 1e-5);
        Assert.Equal(expected * Level, right[^1], 1e-5);
    }

    [Fact]
    public void SoundOutOfReachIsNotPlayed()
    {
        AddConstant();
        Play(0, new Vector3(0, 0, 100));

        var (left, _) = Mix(Block);

        Assert.All(left, sample => Assert.Equal(0, sample));
        Assert.Equal(0u, _mixer.Stats.Tracked);
        Assert.Equal(0u, _mixer.Stats.Dropped);
    }

    [Fact]
    public void SoundIsLouderInTheEarItIsCloserTo()
    {
        AddConstant();
        var middle = Ears(new Vector3(0, 0, -2));
        var right = Ears(new Vector3(2, 0, 0));
        var left = Ears(new Vector3(-2, 0, 0));
        var behind = Ears(new Vector3(0, 0, 2));
        var above = Ears(new Vector3(0, 2, 0));

        Assert.Equal(new Vector2(Level), middle);
        Assert.Equal(middle, behind);
        Assert.Equal(middle, above);
        Assert.True(right.Y > 3 * right.X && right.X > 0, $"{right}");
        Assert.Equal(right.X, left.Y, 1e-6f);
        Assert.Equal(right.Y, left.X, 1e-6f);
        Assert.Equal(middle.Length(), right.Length(), 1e-5f);
    }

    [Fact]
    public void SoundMovesToTheMiddleWhenItPassesTheHead()
    {
        AddConstant();
        f32 Side(f32 x) => Ears(new Vector3(x, 0, 0)) is var ears ? ears.Y - ears.X : 0;
        var last = Side(-2);
        for (var x = -1.75f; x <= 2; x += 0.25f)
        {
            var side = Side(x);
            Assert.InRange(side, last + 1e-4f, last + 0.1f);
            last = side;
        }
    }

    [Fact]
    public void DirectionsAreThoseOfTheListener()
    {
        AddConstant();
        // Looks along +X from (10, 0, 0), so its right is +Z.
        Submit(new AudioCommand { Kind = AudioCommandKind.Listener, Position = new Vector3(10, 0, 0), Right = Vector3.UnitZ });

        Assert.Equal(new Vector2(Level), Ears(new Vector3(12, 0, 0)));
        Assert.True(Ears(new Vector3(10, 0, 2)) is var toTheRight && toTheRight.Y > toTheRight.X);
    }

    [Fact]
    public void LoudestVoicesAreHeard()
    {
        Use(maxVoices: 2);
        AddConstants(10 * Block);
        Play(0, null, 0.1f);
        Play(1, null, 0.4f);
        Play(2, null, 0.2f);

        var (left, _) = Mix(Block);

        Assert.All(left, sample => Assert.Equal(0.6f * Level, sample, 1e-5f));
        Assert.Equal((2u, 3u, 0u), (_mixer.Stats.Heard, _mixer.Stats.Tracked, _mixer.Stats.Dropped));
    }

    [Fact]
    public void DistanceCountsForWhichVoicesAreHeard()
    {
        Use(maxVoices: 1);
        AddConstants(10 * Block);
        Play(0, new Vector3(0, 0, -20));
        Play(1, null, 0.2f);

        Assert.Equal(0.2f * Level, Mix(Block).Left[^1], 1e-5f);
    }

    [Fact]
    public void OfEquallyLoudVoicesTheNewestAreHeard()
    {
        Use(maxVoices: 2);
        for (var i = 0u; i < 4; i++)
            _mixer.TryAddSound(i, new Sound($"{i}", Rate, Constant(10 * Block, 0.01f * MathF.Pow(2, i))));
        for (var i = 0u; i < 4; i++) Play(i, null);

        Assert.Equal(0.04f + 0.08f, Mix(Block).Left[^1], 1e-5f);
    }

    [Fact]
    public void VoiceThatWasSilencedGoesOnAndComesBack()
    {
        Use(maxVoices: 1);
        var ramp = Ramp(8 * Block);
        _mixer.TryAddSound(0, new Sound("ramp", Rate, ramp));
        _mixer.TryAddSound(1, new Sound("loud", Rate, Constant(2 * Block, Level)));
        Play(0, null, 0.5f);
        Mix(Block);
        Play(1, null);
        Mix(2 * Block);

        // One block to fade in again.
        Mix(Block);
        var (left, _) = Mix(Block);

        for (var i = 0; i < Block; i++) Assert.Equal(0.5f * ramp[4 * Block + i], left[i], 1e-6f);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(64)]
    [InlineData(255)]
    public void LoudestAreFoundAmongMany(i32 maxVoices)
    {
        Use(maxVoices);
        var random = new Random(maxVoices);
        _mixer.TryAddSound(0, new Sound("one", Rate, Constant(Block * 2, 0.001f)));
        f32[] volumes = [.. Enumerable.Range(0, 256).Select(_ => random.Next(1, 40) / 40f)];
        foreach (var volume in volumes) Play(0, null, volume);

        var expected = volumes.OrderDescending().Take(maxVoices).Sum() * 0.001f;
        Assert.Equal(expected, Mix(Block).Left[^1], 1e-5f);
        Assert.Equal((u32)maxVoices, _mixer.Stats.Heard);
    }

    [Fact]
    public void WithoutPlaceForMoreTheQuietestThatPlaysOnceIsDropped()
    {
        _mixer.TryAddSound(0, new Sound("one", Rate, Constant(Block * 8, 0.001f)));
        Play(0, null, 0.1f);
        for (var i = 0u; i < 255; i++) Loop(i, 0, null, 0.05f);
        Mix(Block);
        Assert.Equal((256u, 0u), (_mixer.Stats.Tracked, _mixer.Stats.Dropped));

        // Quieter than the only other one that plays once.
        Play(0, null, 0.09f);
        Mix(Block);
        Assert.Equal((256u, 1u), (_mixer.Stats.Tracked, _mixer.Stats.Dropped));

        // Takes the place of the first sound.
        Loop(255, 0, null, 0.01f);
        Mix(Block);
        Assert.Equal((256u, 2u), (_mixer.Stats.Tracked, _mixer.Stats.Dropped));

        // Now there are only loops, which stay.
        Play(0, null);
        Mix(Block);
        Assert.Equal((256u, 3u), (_mixer.Stats.Tracked, _mixer.Stats.Dropped));
    }

    [Fact]
    public void LoopRepeatsWithoutSeam()
    {
        const i32 length = 480;
        var wave = Sine(length, 200);
        _mixer.TryAddSound(0, new Sound("wave", Rate, wave));
        Loop(7, 0, null);

        Mix(Block);
        var (left, _) = Mix(5000);

        for (var i = 0; i < left.Length; i++) Assert.Equal(wave[(Block + i) % length], left[i], 1e-5f);
        Assert.Equal(1u, _mixer.Stats.Tracked);
    }

    [Fact]
    public void LoopHasNoSeamAtOtherPitches()
    {
        _mixer.TryAddSound(0, new Sound("wave", Rate, Sine(480, 200)));
        Loop(7, 0, null, 1, 1.37f);
        Mix(Block);

        var (left, _) = Mix(5000);

        for (var i = 0; i < left.Length; i++)
            Assert.Equal(Level * Math.Sin(Math.Tau * 200 * 1.37 * (Block + i) / Rate), left[i], 1e-3);
    }

    [Fact]
    public void LoopFadesInAndOut()
    {
        AddConstant();
        Loop(3, 0, null);
        var starts = Mix(2 * Block).Left;
        Submit(new AudioCommand { Kind = AudioCommandKind.Stop, Loop = 3 });
        var stops = Mix(2 * Block).Left;

        f32[] all = [0, .. starts, .. stops];
        for (var i = 1; i < all.Length; i++) Assert.InRange(MathF.Abs(all[i] - all[i - 1]), 0, 1.01f * Level / Block);
        Assert.Equal(Level, starts[^1], 1e-6f);
        Assert.Equal(0, stops[^1]);
        Assert.Equal(0u, _mixer.Stats.Tracked);
    }

    [Fact]
    public void LoopGlidesToItsNewPlace()
    {
        AddConstant();
        Loop(3, 0, new Vector3(-2, 0, 0));
        Loop(4, 0, null, 0);
        Mix(2 * Block);
        Submit(new AudioCommand
        {
            Kind = AudioCommandKind.Change, Loop = 3, InWorld = 1, Position = new Vector3(2, 0, 0), Volume = 1, Pitch = 1,
        });

        var (left, right) = Mix(2 * Block);

        for (var i = 1; i < left.Length; i++)
        {
            Assert.True(left[i] <= left[i - 1] && right[i] >= right[i - 1]);
            Assert.InRange(left[i - 1] - left[i], 0, 2 * Level / Block);
        }

        Assert.True(right[^1] > 3 * left[^1]);
    }

    [Fact]
    public void PitchChangesFrequencyAndLength()
    {
        _mixer.TryAddSound(0, new Sound("wave", Rate, Sine(4800, 500)));
        Play(0, null, 1, 2);

        var (left, _) = Mix(3000);

        for (var i = 0; i < 2300; i++) Assert.Equal(Level * Math.Sin(Math.Tau * 1000 * i / Rate), left[i], 1e-3);
        Assert.All(left[2400..], sample => Assert.Equal(0, sample));
    }

    [Theory]
    [InlineData(22050)]
    [InlineData(44100)]
    [InlineData(96000)]
    public void SoundsWithOtherSampleRatesKeepTheirPitch(i32 rate)
    {
        _mixer.TryAddSound(0, new Sound("wave", rate, Sine(rate / 10, 500, rate)));
        Play(0, null);

        var (left, _) = Mix(4700);

        // The first few are bent, as there is silence before them.
        for (var i = 8; i < left.Length; i++) Assert.Equal(Level * Math.Sin(Math.Tau * 500 * i / Rate), left[i], 1e-3);
    }

    [Fact]
    public void HowMuchTheDeviceTakesAtOnceDoesNotChangeTheSound()
    {
        var ramp = Ramp(3000);
        f32[] MixIn(i32 frames)
        {
            using var mixer = new NativeMixer(8);
            mixer.TryAddSound(0, new Sound("ramp", 44100, ramp, range: Range));
            mixer.TrySubmit(PlayCommand(0, new Vector3(3, 0, 1), 1, 1.1f), 0);
            List<f32> all = [];
            while (all.Count < 6000)
            {
                var stereo = new f32[frames * 2];
                mixer.Mix(stereo, Rate);
                all.AddRange(stereo);
            }

            return [.. all.Take(6000)];
        }

        var expected = MixIn(1000);
        Assert.Equal(expected, MixIn(96));
        Assert.Equal(expected, MixIn(1));
    }

    [Fact]
    public void ManyLoudSoundsStayBelowFullScale()
    {
        _mixer.TryAddSound(0, new Sound("loud", Rate, Constant(Block, 0.9f)));
        for (var i = 0; i < 60; i++) Play(0, null);

        Assert.All(Mix(Block).Left, sample => Assert.InRange(sample, 0.95f, 1));
    }

    [Fact]
    public void VolumeIsForEverything()
    {
        AddConstant();
        Submit(new AudioCommand { Kind = AudioCommandKind.Volume, Volume = 0.5f });
        Play(0, null);
        Assert.Equal(0.5f * Level, Mix(Block).Left[^1], 1e-6f);
    }

    [Fact]
    public void ResetStopsEverything()
    {
        AddConstant();
        Play(0, null);
        Loop(1, 0, null);
        Mix(Block);
        Submit(new AudioCommand { Kind = AudioCommandKind.Reset });
        Assert.All(Mix(Block).Left, sample => Assert.Equal(0, sample));
    }

    [Theory]
    [InlineData(f32.NaN)]
    [InlineData(f32.PositiveInfinity)]
    [InlineData(f32.NegativeInfinity)]
    [InlineData(-1f)]
    public void NonsenseDoesNotSpoilOtherSounds(f32 value)
    {
        _mixer.TryAddSound(0, new Sound("quiet", Rate, Constant(100 * Block, 0.001f)));
        Loop(1, 0, new Vector3(value == -1 ? f32.NaN : value, 0, 0));
        Loop(2, 0, null, value == f32.PositiveInfinity ? f32.NaN : value);
        Loop(3, 0, null, 1, value);
        Mix(Block);
        foreach (var loop in (u32[])[1, 2, 3]) Submit(new AudioCommand { Kind = AudioCommandKind.Stop, Loop = loop });
        Mix(Block);
        Play(0, null);

        Assert.All(Mix(Block).Left, sample => Assert.Equal(0.001f, sample));
    }

    [Fact]
    public void FullQueueRefusesCommandsAndKeepsPlacesFree()
    {
        AddConstant();
        var play = PlayCommand(0, null, 0, 1);
        var taken = 0;
        while (_mixer.TrySubmit(play, 1024)) taken++;
        Assert.Equal(4096 - 1024, taken);
        while (_mixer.TrySubmit(play, 0)) taken++;
        Assert.Equal(4096, taken);

        Mix(1);
        Assert.True(_mixer.TrySubmit(play, 1024));
    }

    private void Use(i32 maxVoices)
    {
        _mixer.Dispose();
        _mixer = new NativeMixer(maxVoices);
    }

    private void AddConstant() => _mixer.TryAddSound(0, new Sound("constant", Rate, Constant(100 * Block, Level), range: Range));

    private void AddConstants(i32 frames)
    {
        for (var i = 0u; i < 3; i++) _mixer.TryAddSound(i, new Sound($"{i}", Rate, Constant(frames, Level), range: Range));
    }

    /// <summary>The volume of a sound at this place in both ears.</summary>
    private Vector2 Ears(Vector3 position)
    {
        Loop(99, 0, position);
        Mix(Block);
        var (left, right) = Mix(Block);
        Submit(new AudioCommand { Kind = AudioCommandKind.Stop, Loop = 99 });
        Mix(Block);
        return new Vector2(left[^1], right[^1]);
    }

    private void Play(u32 sound, Vector3? position, f32 volume = 1, f32 pitch = 1) =>
        Submit(PlayCommand(sound, position, volume, pitch));

    private void Loop(u32 loop, u32 sound, Vector3? position, f32 volume = 1, f32 pitch = 1) =>
        Submit(PlayCommand(sound, position, volume, pitch) with { Kind = AudioCommandKind.Loop, Loop = loop });

    private static AudioCommand PlayCommand(u32 sound, Vector3? position, f32 volume, f32 pitch) => new()
    {
        Kind = AudioCommandKind.Play, Sound = sound, InWorld = position is null ? 0u : 1u, Position = position ?? default,
        Volume = volume, Pitch = pitch,
    };

    private void Submit(in AudioCommand command) => Assert.True(_mixer.TrySubmit(command, 0));

    private (f32[] Left, f32[] Right) Mix(i32 frames)
    {
        var stereo = new f32[frames * 2];
        _mixer.Mix(stereo, Rate);
        return ([.. stereo.Where((_, i) => i % 2 == 0)], [.. stereo.Where((_, i) => i % 2 == 1)]);
    }

    private static f32[] Constant(i32 frames, f32 value)
    {
        var samples = new f32[frames];
        samples.AsSpan().Fill(value);
        return samples;
    }

    private static f32[] Ramp(i32 frames) => [.. Enumerable.Range(1, frames).Select(i => Level * i / frames)];

    private static f32[] Sine(i32 frames, f64 frequency, i32 rate = Rate) =>
        [.. Enumerable.Range(0, frames).Select(i => (f32)(Level * Math.Sin(Math.Tau * frequency * i / rate)))];
}
