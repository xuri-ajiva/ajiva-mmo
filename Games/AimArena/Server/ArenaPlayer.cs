using System.Numerics;

namespace AimArena.Server;

/// <summary>A player in the arena, as the server knows it.</summary>
public sealed class ArenaPlayer(i32 number, IArenaClient client)
{
    public i32 Number { get; } = number;
    public IArenaClient Client { get; } = client;

    /// <summary>The eye, where the player last said it is.</summary>
    public Vector3 Eye { get; set; }

    public Weapon Weapon { get; set; }
    public i32 Ammo { get; set; }

    /// <summary>The number of the last shot that counted.</summary>
    public u32 LastShot { get; set; }

    /// <summary>The first tick, as the player sees them, in which it can fire again.</summary>
    public f64 NextShot { get; set; }

    public i32 Points { get; set; }
    public i32 Broken { get; set; }
}
