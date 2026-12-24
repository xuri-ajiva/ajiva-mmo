using System.Numerics;
using System.Runtime.CompilerServices;
using AimArena.Client;
using Client.Audio;
using Server.Common.Assets.Cooking;
using Xunit;

namespace AimArena.Tests;

/// <summary>What the arena plays, on a device that only writes it down.</summary>
public sealed class ArenaSoundsTests
{
    private const int Me = 1, Other = 2;
    private readonly Recorder _audio = new();
    private readonly ArenaSounds _sounds;

    public ArenaSoundsTests() => _sounds = new ArenaSounds(_audio, name => new Sound(name, 48000, [0]));

    [Fact]
    public void Every_sound_has_a_file_that_is_cooked_under_its_key()
    {
        var folder = Path.Combine(Path.GetDirectoryName(Here())!, "..", "Content");
        foreach (var name in ArenaSounds.Names)
        {
            var wav = Path.Combine(folder, "Sounds", name + ".wav");
            Assert.True(File.Exists(wav), $"{wav} is missing");
            Assert.True(WavFile.Read(name, File.ReadAllBytes(wav)).Frames > 0);
            Assert.Equal(SoundCooker.IdOf("Content", $"Sounds/{name}.wav"), ArenaSounds.IdOf(name));
        }
    }

    [Fact]
    public void Own_shots_are_in_both_ears_and_others_come_from_where_they_are()
    {
        _sounds.Shot(Me, Weapon.Sniper, Vector3.One, own: true, 0);
        _sounds.Shot(Other, Weapon.Pistol, Vector3.One, own: false, 0);
        _sounds.Break(Vector3.UnitX, TargetKind.Glass, 10, own: false);
        Assert.Equal([("sniper", null), ("pistol", Vector3.One), ("break-glass", Vector3.UnitX)], _audio.Played);

        _audio.Played.Clear();
        _sounds.Break(Vector3.UnitX, TargetKind.Crate, 10, own: true);
        Assert.Equal([("break-crate", Vector3.UnitX), ("score", null)], _audio.Played);
    }

    [Fact]
    public void A_beam_is_one_loop_that_moves_along_and_ends_after_its_last_shot()
    {
        var now = 0f;
        for (var shot = 0; shot < 50; shot++, now += 0.02f)
        {
            _sounds.Shot(Me, Weapon.Beam, Vector3.Zero, own: true, now);
            _sounds.Shot(Other, Weapon.Beam, new Vector3(shot, 0, 0), own: false, now);
            _sounds.Update(now);
        }

        Assert.Equal(2, _audio.Loops.Count);
        Assert.Null(_audio.Loops[0].Position);
        Assert.Equal(new Vector3(49, 0, 0), _audio.Loops[1].Position);
        Assert.All(_audio.Loops, loop => Assert.False(loop.IsStopped));

        _sounds.Update(now + ArenaSounds.BeamGap);
        Assert.All(_audio.Loops, loop => Assert.True(loop.IsStopped));
        _sounds.Shot(Me, Weapon.Beam, Vector3.Zero, own: true, now + 1);
        Assert.Equal(3, _audio.Loops.Count);
    }

    [Fact]
    public void Many_hits_at_once_are_one_sound()
    {
        for (var pellet = 0; pellet < 9; pellet++) _sounds.Hit(1);
        Assert.Single(_audio.Played);
        _sounds.Hit(1 + ArenaSounds.BetweenHits);
        Assert.Equal(2, _audio.Played.Count);
    }

    private static string Here([CallerFilePath] string path = "") => path;

    private sealed class Recorder : IAudio
    {
        private readonly NoAudio _silent = new();

        public List<(string Name, Vector3? At)> Played { get; } = [];
        public List<SoundLoop> Loops { get; } = [];
        public float Volume { get; set; } = 1;

        public void SetListener(AudioListener listener)
        {
        }

        public void Play(Sound sound, float volume = 1, float pitch = 1) => Played.Add((sound.Name, null));
        public void PlayAt(Sound sound, Vector3 position, float volume = 1, float pitch = 1) => Played.Add((sound.Name, position));
        public SoundLoop Loop(Sound sound, float volume = 1, float pitch = 1) => Keep(_silent.Loop(sound, volume, pitch));
        public SoundLoop LoopAt(Sound sound, Vector3 position, float volume = 1, float pitch = 1) => Keep(_silent.LoopAt(sound, position, volume, pitch));

        private SoundLoop Keep(SoundLoop loop)
        {
            Loops.Add(loop);
            return loop;
        }
    }
}
