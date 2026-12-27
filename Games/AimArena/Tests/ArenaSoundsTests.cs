using System.Numerics;
using System.Runtime.CompilerServices;
using AimArena.Client;
using Engine.Client.Audio;
using Engine.Common.Physics;
using Engine.Server.Core.Assets.Cooking;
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
        _sounds.Shot(Me, Weapon.Sniper, Vector3.One, own: true);
        _sounds.Shot(Other, Weapon.Pistol, Vector3.One, own: false);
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
            _sounds.Update(now);
            _sounds.Shot(Me, Weapon.Beam, Vector3.Zero, own: true);
            _sounds.Shot(Other, Weapon.Beam, new Vector3(shot, 0, 0), own: false);
        }

        Assert.Equal(2, _audio.Loops.Count);
        Assert.Null(_audio.Loops[0].Position);
        Assert.Equal(new Vector3(49, 0, 0), _audio.Loops[1].Position);
        Assert.All(_audio.Loops, loop => Assert.False(loop.IsStopped));

        _sounds.Update(now + ArenaSounds.BeamGap);
        Assert.All(_audio.Loops, loop => Assert.True(loop.IsStopped));
        _sounds.Shot(Me, Weapon.Beam, Vector3.Zero, own: true);
        Assert.Equal(3, _audio.Loops.Count);
    }

    [Fact]
    public void Many_hits_at_once_are_one_sound()
    {
        for (var pellet = 0; pellet < 9; pellet++) _sounds.Hit();
        Assert.Single(_audio.Played);
        _sounds.Update(ArenaSounds.BetweenHits);
        _sounds.Hit();
        Assert.Equal(2, _audio.Played.Count);
    }

    [Fact]
    public void What_hits_a_wall_sounds_like_its_material_louder_the_faster_and_not_all_the_time()
    {
        var world = new PhysicsWorld();
        var wall = Body(BodyType.Static, SurfaceMaterial.Metal, CollisionLayer.World);
        var crate = Body(BodyType.Dynamic, SurfaceMaterial.Wood);
        var glass = Body(BodyType.Dynamic, SurfaceMaterial.Glass);
        var other = Body(BodyType.Dynamic, SurfaceMaterial.Glass);

        Hit(wall, crate, 3);
        Hit(wall, crate, 3); // another triangle of the same wall
        Assert.Equal([("impact-metal", Vector3.One), ("impact-wood", Vector3.One)], _audio.Played);
        Assert.True(_audio.Volumes[0] < _audio.Volumes[1]);

        Hit(glass, other, 1.1f); // too soft
        Hit(glass, other, 9);
        Assert.Equal(("impact-glass", Vector3.One), Assert.Single(_audio.Played.Skip(2)));
        Assert.True(_audio.Volumes[2] > _audio.Volumes[1]);

        _sounds.Update(ArenaSounds.BetweenImpacts);
        Hit(wall, crate, 3);
        Assert.Equal(5, _audio.Played.Count);

        void Hit(BodyId a, BodyId b, float speed) => _sounds.OnImpact(world, new Impact(a, b, Vector3.One, speed));

        BodyId Body(BodyType type, SurfaceMaterial surface, CollisionLayer layer = CollisionLayer.Object) =>
            world.CreateBody(new BodyDesc(new SphereShape(0.5f)) { Type = type, Layer = layer, Material = SurfaceMaterials.Get(surface) });
    }

    [Theory]
    [InlineData(4.5f, false, 4.5f / Footsteps.WalkStride)]
    [InlineData(9, true, 9 / Footsteps.SprintStride)]
    public void Steps_come_with_the_way_at_any_frame_rate_and_sprinting_is_told_apart(float speed, bool isSprint, float perSecond)
    {
        foreach (var framesPerSecond in (int[])[60, 1000])
        {
            var (steps, count, lastFoot) = (new Footsteps(), 0, false);
            for (var frame = 0; frame < framesPerSecond * 10; frame++)
            {
                if (!steps.Move(speed, isGrounded: true, 1f / framesPerSecond, out var sprints)) continue;
                Assert.Equal(isSprint, sprints);
                if (count++ > 0) Assert.NotEqual(lastFoot, steps.IsLeft);
                lastFoot = steps.IsLeft;
            }

            Assert.InRange(count, perSecond * 10 - 1, perSecond * 10 + 1);
        }
    }

    [Fact]
    public void Landing_is_a_step_but_standing_and_flying_are_none()
    {
        var steps = new Footsteps();
        for (var frame = 0; frame < 60; frame++) Assert.False(steps.Move(0, isGrounded: true, 1 / 60f, out _));
        for (var frame = 0; frame < 30; frame++) Assert.False(steps.Move(4, isGrounded: false, 1 / 60f, out _));
        Assert.True(steps.Move(0, isGrounded: true, 1 / 60f, out var hard));
        Assert.True(hard);
        Assert.False(steps.Move(0, isGrounded: true, 1 / 60f, out _));
    }

    private static string Here([CallerFilePath] string path = "") => path;

    private sealed class Recorder : IAudio
    {
        private readonly NoAudio _silent = new();

        public List<(string Name, Vector3? At)> Played { get; } = [];
        public List<float> Volumes { get; } = [];
        public List<SoundLoop> Loops { get; } = [];
        public float Volume { get; set; } = 1;
        public bool Muted { get; set; }

        public void SetListener(AudioListener listener)
        {
        }

        public void Play(Sound sound, float volume = 1, float pitch = 1) => Add(sound, null, volume);
        public void PlayAt(Sound sound, Vector3 position, float volume = 1, float pitch = 1) => Add(sound, position, volume);
        public SoundLoop Loop(Sound sound, float volume = 1, float pitch = 1) => Keep(_silent.Loop(sound, volume, pitch));
        public SoundLoop LoopAt(Sound sound, Vector3 position, float volume = 1, float pitch = 1) => Keep(_silent.LoopAt(sound, position, volume, pitch));

        private void Add(Sound sound, Vector3? at, float volume)
        {
            Played.Add((sound.Name, at));
            Volumes.Add(volume);
        }

        private SoundLoop Keep(SoundLoop loop)
        {
            Loops.Add(loop);
            return loop;
        }
    }
}
