using Engine.Client.Audio;
using Xunit;

namespace Tests.Client.Audio;

public class TestSoundsTests
{
    public static TheoryData<Sound> All => [TestSounds.Shot, TestSounds.Hit, TestSounds.Break, TestSounds.Beam];

    [Theory]
    [MemberData(nameof(All), DisableDiscoveryEnumeration = true)]
    public void SoundsAreLoudAndNotCut(Sound sound)
    {
        Assert.All(sound.Left, sample => Assert.True(f32.IsFinite(sample)));
        Assert.InRange(sound.Left.Max(MathF.Abs), 0.4f, 0.95f);
        if (sound != TestSounds.Beam) Assert.InRange(MathF.Abs(sound.Left[^1]), 0, 0.001f);
    }

    [Fact]
    public void BeamLeadsBackToItsStart()
    {
        var samples = TestSounds.Beam.Left;
        var steepest = samples.Zip(samples[1..], (a, b) => MathF.Abs(b - a)).Max();
        Assert.InRange(MathF.Abs(samples[0] - samples[^1]), 0, steepest);
    }
}
