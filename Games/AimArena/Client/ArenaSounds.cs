using System.Numerics;
using Engine.Client.Audio;
using Engine.Client.Core.Game;
using Engine.Common.Core.Assets;
using Engine.Common.Physics;

namespace AimArena.Client;

/// <summary>
/// What is heard of the arena: the player's own weapon and what it gets for a shot in both ears, everything else from
/// where it happens. For the update thread.
/// </summary>
/// <param name="find">A sound by its name, or null while it isn't loaded.</param>
public sealed class ArenaSounds(IAudio audio, Func<string, Sound?> find) : IImpactListener
{
    private const string Beam = "beam", HitTarget = "hit", Score = "score", Take = "take", Click = "empty";

    /// <summary>One for each foot.</summary>
    private static readonly string[] Walk = ["walk-1", "walk-2"], Sprint = ["sprint-1", "sprint-2"];

    /// <summary>The names of all sounds, which are files in the content's Sounds folder.</summary>
    public static readonly string[] Names =
    [
        .. Enum.GetValues<Weapon>().Select(NameOf), .. Enum.GetValues<TargetKind>().Select(NameOf),
        .. Enum.GetValues<SurfaceMaterial>().Select(NameOf).Distinct(), .. Walk, .. Sprint, HitTarget, Score, Take, Click,
    ];

    /// <summary>A beam is a shot every tick; it goes on over this long without one.</summary>
    public const f32 BeamGap = 0.15f;

    /// <summary>Pellets and the beam hit many times at once, which would only be louder.</summary>
    public const f32 BetweenHits = 0.06f;

    /// <summary>One body isn't heard more often than this: it tumbles, and touches several triangles of a wall.</summary>
    public const f32 BetweenImpacts = 0.12f;

    /// <summary>Slower impacts, in m/s, are silent, and from the higher speed on they are as loud as they get.</summary>
    private const f32 SoftImpact = 1.5f, HardImpact = 12;

    private const f32 OwnWeapon = 0.55f, OwnBeam = 0.4f, OwnWalk = 0.22f, OwnSprint = 0.35f, PitchChange = 0.04f;

    /// <summary>Of walls and floors that something hits; they are heard behind it.</summary>
    private const f32 LevelImpact = 0.35f;

    /// <summary>A target that gives more than this sounds like it.</summary>
    private const i32 ManyPoints = 20;

    private readonly Dictionary<i32, (SoundLoop Loop, f32 Until)> _beams = [];
    private readonly Dictionary<BodyId, f32> _quietUntil = [];
    private readonly Random _random = new();
    private f32 _now;
    private f32 _nextHit;

    public static AssetId IdOf(string name) => AssetId.FromKey($"content/sounds/{name}/sound");

    private static string NameOf(Weapon weapon) => weapon.ToString().ToLowerInvariant();
    private static string NameOf(TargetKind kind) => $"break-{kind.ToString().ToLowerInvariant()}";

    private static string NameOf(SurfaceMaterial surface) =>
        $"impact-{(surface == SurfaceMaterial.Default ? SurfaceMaterial.Stone : surface).ToString().ToLowerInvariant()}";

    /// <summary>Starts loading them, so that none is silent the first time.</summary>
    public void Preload()
    {
        foreach (var name in Names) find(name);
    }

    public void Shot(i32 player, Weapon weapon, Vector3 from, bool own)
    {
        if (weapon == Weapon.Beam)
        {
            HoldBeam(player, from, own);
            return;
        }

        if (find(NameOf(weapon)) is not { } sound) return;
        if (own) audio.Play(sound, OwnWeapon, AnyPitch());
        else audio.PlayAt(sound, from, pitch: AnyPitch());
    }

    private void HoldBeam(i32 player, Vector3 from, bool own)
    {
        if (_beams.TryGetValue(player, out var beam))
        {
            if (!own) beam.Loop.Position = from;
        }
        else
        {
            if (find(Beam) is not { } sound) return;
            beam.Loop = own ? audio.Loop(sound, OwnBeam) : audio.LoopAt(sound, from);
        }

        _beams[player] = beam with { Until = _now + BeamGap };
    }

    /// <summary>One of the player's own shots hit.</summary>
    public void Hit()
    {
        if (_now < _nextHit) return;
        _nextHit = _now + BetweenHits;
        Play(HitTarget, 0.6f);
    }

    public void Break(Vector3 at, TargetKind kind, i32 points, bool own)
    {
        if (find(NameOf(kind)) is { } sound) audio.PlayAt(sound, at, pitch: AnyPitch());
        if (own) Play(Score, 0.6f, points > ManyPoints ? 1.26f : 1);
    }

    public void TakeWeapon() => Play(Take, 0.7f);

    /// <summary>The trigger of a weapon without ammunition.</summary>
    public void Empty() => Play(Click, 0.7f);

    /// <param name="feet">Where somebody else walks, or null for the player itself.</param>
    public void Step(Vector3? feet, bool sprints, bool isLeft)
    {
        if (find((sprints ? Sprint : Walk)[isLeft ? 0 : 1]) is not { } sound) return;
        if (feet is { } at) audio.PlayAt(sound, at, pitch: AnyPitch());
        else audio.Play(sound, sprints ? OwnSprint : OwnWalk, AnyPitch());
    }

    /// <summary>Both sides are heard, each as what it is made of.</summary>
    public void OnImpact(PhysicsWorld physics, in Impact impact)
    {
        if (impact.Speed < SoftImpact || IsQuiet(impact.A) || IsQuiet(impact.B)) return;
        ref readonly var a = ref physics.Get(impact.A);
        ref readonly var b = ref physics.Get(impact.B);
        if (a.Type == BodyType.Dynamic) _quietUntil[impact.A] = _now + BetweenImpacts;
        if (b.Type == BodyType.Dynamic) _quietUntil[impact.B] = _now + BetweenImpacts;

        var force = MathF.Min((impact.Speed - SoftImpact) / (HardImpact - SoftImpact), 1);
        var volume = 0.1f + 0.9f * force;
        var (nameA, nameB) = (NameOf(a.Material.Surface), NameOf(b.Material.Surface));
        if (nameA == nameB)
        {
            PlayAt(nameA, impact.At, volume);
            return;
        }

        PlayAt(nameA, impact.At, a.Layer == CollisionLayer.World ? volume * LevelImpact : volume);
        PlayAt(nameB, impact.At, b.Layer == CollisionLayer.World ? volume * LevelImpact : volume);
    }

    private bool IsQuiet(BodyId body) => _quietUntil.TryGetValue(body, out var until) && _now < until;

    /// <summary>Call at the start of every frame, with the time in seconds: ends the beams of those who let go.</summary>
    public void Update(f32 now)
    {
        _now = now;
        foreach (var (body, until) in _quietUntil)
            if (now >= until) _quietUntil.Remove(body);

        foreach (var (player, beam) in _beams)
        {
            if (now <= beam.Until) continue;
            beam.Loop.Stop();
            _beams.Remove(player);
        }
    }

    private void Play(string name, f32 volume, f32 pitch = 1)
    {
        if (find(name) is { } sound) audio.Play(sound, volume, pitch);
    }

    private void PlayAt(string name, Vector3 at, f32 volume)
    {
        if (find(name) is { } sound) audio.PlayAt(sound, at, volume, AnyPitch());
    }

    /// <summary>The same sound many times in a row is heard as a machine.</summary>
    private f32 AnyPitch() => 1 + (_random.NextSingle() * 2 - 1) * PitchChange;
}
