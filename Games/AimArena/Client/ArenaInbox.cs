using System.Collections.Concurrent;
using System.Numerics;

namespace AimArena.Client;

/// <summary>Keeps what the server says until <see cref="ArenaPlay"/> takes it in, whichever thread it arrives on.</summary>
public sealed class ArenaInbox : IArenaClient
{
    private readonly ConcurrentQueue<Action<ArenaPlay>> _heard = [];

    public void TakeIn(ArenaPlay play)
    {
        while (_heard.TryDequeue(out var what)) what(play);
    }

    public void Welcome(i32 you, Vector3 feet, f32 yaw) => _heard.Enqueue(play => play.Start(you, feet, yaw));
    public void Loadout(Weapon weapon, i32 ammo, u32 after) => _heard.Enqueue(play => play.Take(weapon, ammo, after));
    public void Shot(i32 player, Weapon weapon, u32 shot, Vector3 from, Vector3 aim) => _heard.Enqueue(play => play.ShowShot(weapon, shot, from, aim, own: false));
    public void Hit(Vector3 at, i32 damage) => _heard.Enqueue(play => play.ShowHit(at));
    public void Broken(Vector3 at, TargetKind kind, i32 by, i32 points) => _heard.Enqueue(play => play.ShowBreak(at, kind, by, points));

    public void Scores(ReadOnlySpan<PlayerScore> scores)
    {
        var all = scores.ToArray(); // the span is only valid during the call
        _heard.Enqueue(play => play.ShowScores(all));
    }
}
