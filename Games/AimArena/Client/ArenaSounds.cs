using System.Numerics;
using Client.Audio;
using Common.Assets;

namespace AimArena.Client;

/// <summary>
/// What is heard of the arena: the player's own weapon and what it gets for a shot in both ears, everything else from
/// where it happens. For the update thread; times are in seconds.
/// </summary>
/// <param name="find">A sound by its name, or null while it isn't loaded.</param>
public sealed class ArenaSounds(IAudio audio, Func<string, Sound?> find)
{
    private const string Beam = "beam", HitTarget = "hit", Score = "score", Take = "take", Click = "empty";

    /// <summary>The names of all sounds, which are files in the content's Sounds folder.</summary>
    public static readonly string[] Names =
    [
        .. Enum.GetValues<Weapon>().Select(NameOf), .. Enum.GetValues<TargetKind>().Select(NameOf), HitTarget, Score, Take, Click,
    ];

    /// <summary>A beam is a shot every tick; it goes on over this long without one.</summary>
    public const f32 BeamGap = 0.15f;

    /// <summary>Pellets and the beam hit many times at once, which would only be louder.</summary>
    public const f32 BetweenHits = 0.06f;

    private const f32 OwnWeapon = 0.55f, OwnBeam = 0.4f, PitchChange = 0.04f;

    /// <summary>A target that gives more than this sounds like it.</summary>
    private const i32 ManyPoints = 20;

    private readonly Dictionary<i32, (SoundLoop Loop, f32 Until)> _beams = [];
    private readonly List<i32> _ended = [];
    private readonly Random _random = new();
    private f32 _nextHit;

    public static AssetId IdOf(string name) => AssetId.FromKey($"content/sounds/{name}/sound");

    private static string NameOf(Weapon weapon) => weapon.ToString().ToLowerInvariant();
    private static string NameOf(TargetKind kind) => $"break-{kind.ToString().ToLowerInvariant()}";

    /// <summary>Starts loading them, so that none is silent the first time.</summary>
    public void Preload()
    {
        foreach (var name in Names) find(name);
    }

    public void Shot(i32 player, Weapon weapon, Vector3 from, bool own, f32 now)
    {
        if (weapon == Weapon.Beam)
        {
            HoldBeam(player, from, own, now);
            return;
        }

        if (find(NameOf(weapon)) is not { } sound) return;
        if (own) audio.Play(sound, OwnWeapon, AnyPitch());
        else audio.PlayAt(sound, from, pitch: AnyPitch());
    }

    private void HoldBeam(i32 player, Vector3 from, bool own, f32 now)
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

        _beams[player] = beam with { Until = now + BeamGap };
    }

    /// <summary>One of the player's own shots hit.</summary>
    public void Hit(f32 now)
    {
        if (now < _nextHit) return;
        _nextHit = now + BetweenHits;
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

    /// <summary>Call every frame: ends the beams of those who let go.</summary>
    public void Update(f32 now)
    {
        _ended.Clear();
        foreach (var (player, beam) in _beams)
            if (now > beam.Until) _ended.Add(player);
        foreach (var player in _ended)
            if (_beams.Remove(player, out var beam)) beam.Loop.Stop();
    }

    private void Play(string name, f32 volume, f32 pitch = 1)
    {
        if (find(name) is { } sound) audio.Play(sound, volume, pitch);
    }

    /// <summary>The same sound many times in a row is heard as a machine.</summary>
    private f32 AnyPitch() => 1 + (_random.NextSingle() * 2 - 1) * PitchChange;
}
