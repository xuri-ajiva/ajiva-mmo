using System.Numerics;
using Engine.Common.Core.Networking.Rpc;

namespace AimArena;

/// <summary>What players do in the arena. Implemented by its game servers.</summary>
[RpcSystem("arena.player", 1)]
public interface IArenaPlayer : IRpcSystem
{
    /// <summary>
    /// Fires once. The server checks that the player could, and works out what the shot hits in the world the player saw.
    /// </summary>
    /// <param name="tick">The cluster tick the player saw when firing, with the fraction to the next one.</param>
    /// <param name="shot">Counts the player's shots, and decides where pellets go (<see cref="WeaponStats.DirectionOf"/>).</param>
    /// <param name="from">The player's eye.</param>
    /// <param name="aim">A unit vector.</param>
    void Fire(f64 tick, Weapon weapon, u32 shot, Vector3 from, Vector3 aim);
}

/// <summary>Implemented by the arena's clients.</summary>
[RpcSystem("arena.client", 1)]
public interface IArenaClient : IRpcSystem
{
    /// <summary>The player takes part.</summary>
    /// <param name="you">Its number, as in the other calls.</param>
    /// <param name="feet">Where it starts.</param>
    /// <param name="yaw">Where it looks then, in degrees.</param>
    void Welcome(i32 you, Vector3 feet, f32 yaw);

    /// <summary>The one weapon the player has from now on.</summary>
    /// <param name="ammo">What was left after shot number <paramref name="after"/>; the server hadn't heard of later ones.</param>
    void Loadout(Weapon weapon, i32 ammo, u32 after);

    /// <summary>Someone else fired.</summary>
    void Shot(i32 player, Weapon weapon, u32 shot, Vector3 from, Vector3 aim);

    /// <summary>One of the player's own shots hit a target.</summary>
    void Hit(Vector3 at, i32 damage);

    void Broken(Vector3 at, TargetKind kind, i32 by, i32 points);

    /// <summary>Everyone's score, the best first.</summary>
    void Scores(ReadOnlySpan<PlayerScore> scores);
}

public readonly record struct PlayerScore(i32 Player, i32 Points, i32 Broken);
