using System.Numerics;

namespace AimArena;

public enum Weapon : u8
{
    Pistol,
    Rifle,
    Shotgun,
    Sniper,
    Beam,
}

/// <summary>What a weapon does. Client and server go by the same numbers.</summary>
/// <param name="Damage">Of each pellet.</param>
/// <param name="Interval">Ticks from one shot to the next.</param>
/// <param name="Speed">Of its bullets, in m/s; 0 hits in the same moment.</param>
/// <param name="Spread">Half the angle of the cone the pellets fly in, in radians.</param>
/// <param name="Automatic">Goes on firing while the button is held.</param>
public sealed record WeaponStats(Weapon Weapon, i32 Damage, i32 Interval, i32 Ammo, f32 Speed, i32 Pellets = 1, f32 Spread = 0,
    bool Automatic = false)
{
    /// <summary>How far a shot goes, in metres.</summary>
    public const f32 Range = 150;

    private static readonly WeaponStats[] All =
    [
        new(Weapon.Pistol, Damage: 35, Interval: 12, Ammo: 15, Speed: 90),
        new(Weapon.Rifle, Damage: 22, Interval: 5, Ammo: 40, Speed: 160, Spread: 0.006f, Automatic: true),
        new(Weapon.Shotgun, Damage: 18, Interval: 40, Ammo: 8, Speed: 70, Pellets: 9, Spread: 0.06f),
        new(Weapon.Sniper, Damage: 120, Interval: 60, Ammo: 6, Speed: 0),
        // One tick of the beam is one shot, so holding it on a target for a second breaks it.
        new(Weapon.Beam, Damage: 2, Interval: 1, Ammo: 300, Speed: 0, Automatic: true),
    ];

    public static WeaponStats Of(Weapon weapon) => All[(i32)weapon];

    public static bool Exists(Weapon weapon) => (i32)weapon < All.Length;

    /// <summary>Where a pellet of a shot goes. Everyone who knows the shot's number works out the same.</summary>
    /// <param name="aim">A unit vector.</param>
    public Vector3 DirectionOf(u32 shot, i32 pellet, Vector3 aim)
    {
        if (Spread == 0) return aim;
        var random = new Random(HashOf(shot, pellet));
        var angle = random.NextSingle() * MathF.Tau;
        var offset = MathF.Sqrt(random.NextSingle()) * MathF.Tan(Spread);
        var right = Vector3.Normalize(Vector3.Cross(aim, MathF.Abs(aim.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
        var up = Vector3.Cross(right, aim);
        return Vector3.Normalize(aim + (right * MathF.Cos(angle) + up * MathF.Sin(angle)) * offset);
    }

    // HashCode is seeded differently in every process.
    private static i32 HashOf(u32 shot, i32 pellet) => (i32)((shot * 2654435761u) ^ ((u32)pellet * 40503u));
}
