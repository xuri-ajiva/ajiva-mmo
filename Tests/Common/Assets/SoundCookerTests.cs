using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class SoundCookerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ajiva-sound-" + Guid.NewGuid().ToString("N"), "GameData");

    public SoundCookerTests() => Directory.CreateDirectory(Path.Combine(_root, "Sounds"));

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);

    [Fact]
    public void A_sound_keeps_its_samples_and_gets_the_default_settings()
    {
        var (entry, header, blob) = Cook([0, 0.5f, -1, 0.25f, 1, -0.25f], 44100, 2);

        Assert.Equal((AssetId.FromKey("gamedata/sounds/shot/sound"), AssetType.Sound, "Shot"), (entry.Id, entry.Type, entry.Name));
        Assert.Equal(AssetChannels.Audio, Assert.Single(entry.Blobs).Channel);
        Assert.Equal(new SoundBlobHeader(2, 44100, 3, 2, 100, 1), header);
        Assert.Equal([0, -1, 1], header.Samples(blob, 0));
        Assert.Equal([0.5f, 0.25f, -0.25f], header.Samples(blob, 1).Select(sample => MathF.Round(sample, 4)));
    }

    [Fact]
    public void Settings_come_from_the_file_next_to_it()
    {
        Write("""{ "near": 5, "far": 250, "volume": 0.5, "mono": true }""");
        var (_, header, blob) = Cook([1, 0, -0.5f, -0.5f], 48000, 2);

        Assert.Equal(new SoundBlobHeader(1, 48000, 2, 5, 250, 0.5f), header);
        Assert.Equal([0.25f, -0.25f], header.Samples(blob, 0).Select(sample => MathF.Round(sample, 4)));
    }

    [Fact]
    public void Samples_beyond_full_scale_are_not_cut_off()
    {
        var (_, header, blob) = Cook([2, -1, 0.5f], 48000, 1);
        Assert.Equal([2, -1, 0.5f], header.Samples(blob, 0).Select(sample => MathF.Round(sample, 3)));
    }

    [Theory]
    [InlineData("""{ "near": 0 }""")]
    [InlineData("""{ "near": 5, "far": 5 }""")]
    [InlineData("""{ "volume": -1 }""")]
    [InlineData("""{ "loudness": 1 }""")]
    [InlineData("""{ "near": """)]
    public void Settings_that_make_no_sense_are_refused(string settings)
    {
        Write(settings);
        Assert.Contains("Shot.sound.json", Assert.Throws<InvalidDataException>(() => Cook([0], 48000, 1)).Message);
    }

    [Fact]
    public void Sounds_that_are_too_long_or_no_numbers_are_refused()
    {
        Assert.Throws<InvalidDataException>(() => Cook(new f32[SoundCooker.MaxSeconds * 100 + 1], 100, 1));
        Assert.Throws<InvalidDataException>(() => Cook([0, f32.NaN], 48000, 1));
        Assert.Throws<InvalidDataException>(() => new SoundCooker(new CookSession(new MemoryBlobStore()), new SourceFiles(_root))
            .Cook(Path.Combine(_root, "Sounds", "gone.sound.json")));
    }

    [Theory]
    [InlineData(96000, 1000, 1)]
    [InlineData(88200, 15000, 1)]
    [InlineData(192000, 30000, 0)] // would be heard as 18 kHz
    public void High_sample_rates_are_reduced_to_48_kHz_without_wrong_tones(i32 from, i32 frequency, i32 volume)
    {
        // Whole periods, so that also the seam of a loop is checked.
        var samples = Enumerable.Range(0, from / 10).Select(i => (f32)Math.Sin(Math.Tau * frequency * i / from)).ToArray();
        var (_, header, blob) = Cook(samples, from, 1);

        Assert.Equal((48000u, 4800u), (header.SampleRate, header.Frames));
        var reduced = header.Samples(blob, 0);
        for (var i = 0; i < reduced.Length; i++)
            Assert.Equal(volume * Math.Sin(Math.Tau * frequency * i / 48000), reduced[i], 0.001);
    }

    [Fact]
    public void Blobs_that_are_no_sound_are_refused()
    {
        var (_, _, blob) = Cook([0, 1], 48000, 1);
        Assert.Throws<InvalidDataException>(() => SoundBlobHeader.Read(blob.AsSpan(0, blob.Length - 1)));
        Assert.Throws<InvalidDataException>(() => SoundBlobHeader.Read([]));
        foreach (var place in (i32[])[0, 4, 6, 11, 12, 19, 23, 27])
        {
            var broken = blob.ToArray();
            broken[place] ^= 0xFF;
            Assert.Throws<InvalidDataException>(() => SoundBlobHeader.Read(broken));
        }
    }

    private void Write(string settings) => File.WriteAllText(Path.Combine(_root, "Sounds", "Shot.sound.json"), settings);

    private (AssetEntry Entry, SoundBlobHeader Header, u8[] Blob) Cook(f32[] samples, i32 sampleRate, i32 channels)
    {
        var wav = Path.Combine(_root, "Sounds", "Shot.wav");
        File.WriteAllBytes(wav, WavFile.Write(samples, sampleRate, channels));
        var session = new CookSession(new MemoryBlobStore());
        var id = new SoundCooker(session, new SourceFiles(_root)).Cook(wav);
        var entry = Assert.Single(session.Entries);
        Assert.Equal(id, entry.Id);
        var blob = BlobContent.Read(session.Store, entry.Blobs[0]);
        return (entry, SoundBlobHeader.Read(blob), blob);
    }
}
