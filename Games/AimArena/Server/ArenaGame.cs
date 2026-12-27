using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Physics;
using Microsoft.Extensions.Logging;

namespace AimArena.Server;

/// <summary>Why a shot didn't count.</summary>
public enum ShotRefusal
{
    None,

    /// <summary>Not a shot at all: no such weapon, or no direction.</summary>
    Malformed,

    /// <summary>The player has another weapon by now, or fired before it heard that.</summary>
    OtherWeapon,

    /// <summary>It or a later one was there before.</summary>
    Repeated,
    TooSoon,
    NoAmmo,

    /// <summary>The player says it saw a tick that is too long ago, or hasn't been yet.</summary>
    WrongTick,

    /// <summary>Not from where the player is.</summary>
    WrongPlace,
}

/// <summary>
/// The arena's rules on one server: who has which weapon, what shots hit, what that breaks and who gets the points. Call
/// it with the world's lock held.
/// </summary>
/// <remarks>
/// A shot flies through the ticks its player saw: it starts in the past, catches up with the server at once with the
/// targets where they were (<see cref="TargetHistory"/>), and then flies on with the ticks. Bullets are no entities;
/// clients draw them from the same call.
/// </remarks>
public sealed class ArenaGame(EcsWorld world, PhysicsWorld physics, f32 tickSeconds, ILogger logger)
{
    /// <summary>How long ago the tick may be that a player saw.</summary>
    public const i32 MaxRewind = TargetHistory.Length - 8;

    /// <summary>
    /// How far from its player a shot may start, in metres. A shot and the player's own position come in different
    /// streams, and it may be running.
    /// </summary>
    private const f32 MaxEyeError = 2;

    private struct Bullet
    {
        public ArenaPlayer Player;
        public i32 Damage;
        public Vector3 Position;
        public Vector3 Direction;
        public f32 Speed;
        public f32 Left;

        /// <summary>When it is at <see cref="Position"/>.</summary>
        public f64 Tick;
    }

    private readonly List<ArenaPlayer> _players = [];
    private readonly List<Bullet> _bullets = [];
    private readonly ComponentStore<Health> _health = world.Store<Health>();
    private readonly ComponentStore<ArenaTarget> _targets = world.Store<ArenaTarget>();
    private i32 _lastNumber;
    private u64 _tick;

    public IReadOnlyList<ArenaPlayer> Players => _players;
    public TargetHistory History { get; } = new();
    public i32 BulletCount => _bullets.Count;

    public ArenaPlayer Join(IArenaClient client, Vector3 feet, f32 yaw)
    {
        var player = new ArenaPlayer(++_lastNumber, client);
        _players.Add(player);
        Tell(player, (player.Number, feet, yaw), static (to, what) => to.Welcome(what.Number, what.feet, what.yaw));
        Give(player, Weapon.Pistol);
        TellScores();
        return player;
    }

    public void Leave(ArenaPlayer player)
    {
        if (!_players.Remove(player)) return;
        _bullets.RemoveAll(bullet => bullet.Player == player);
        TellScores();
    }

    /// <summary>Replaces what the player has, with full ammunition.</summary>
    public void Give(ArenaPlayer player, Weapon weapon)
    {
        (player.Weapon, player.Ammo) = (weapon, WeaponStats.Of(weapon).Ammo);
        Tell(player, player, static (to, me) => to.Loadout(me.Weapon, me.Ammo, me.LastShot));
    }

    /// <summary>See <see cref="IArenaPlayer.Fire"/>.</summary>
    public ShotRefusal Fire(ArenaPlayer player, f64 tick, Weapon weapon, u32 shot, Vector3 from, Vector3 aim)
    {
        var refusal = Check(player, tick, weapon, shot, from, aim);
        if (refusal != ShotRefusal.None)
        {
            logger.LogDebug("Shot {Shot} of player {Player} with {Weapon} doesn't count: {Refusal}", shot, player.Number, weapon, refusal);
            return refusal;
        }

        var stats = WeaponStats.Of(weapon);
        player.LastShot = shot;
        player.Ammo--;
        player.NextShot = Math.Max(player.NextShot, tick) + stats.Interval;
        for (var pellet = 0; pellet < stats.Pellets; pellet++)
        {
            _bullets.Add(new Bullet
            {
                Player = player, Damage = stats.Damage, Position = from, Direction = stats.DirectionOf(shot, pellet, aim),
                Speed = stats.Speed, Left = WeaponStats.Range, Tick = tick,
            });
        }

        foreach (var other in _players)
        {
            if (other == player) continue;
            Tell(other, (player.Number, weapon, shot, from, aim), static (to, what) =>
                to.Shot(what.Number, what.weapon, what.shot, what.from, what.aim));
        }

        return ShotRefusal.None;
    }

    private ShotRefusal Check(ArenaPlayer player, f64 tick, Weapon weapon, u32 shot, Vector3 from, Vector3 aim)
    {
        // Written so that NaN fails.
        if (!WeaponStats.Exists(weapon) || !(MathF.Abs(aim.LengthSquared() - 1) < 0.01f)) return ShotRefusal.Malformed;
        if (weapon != player.Weapon) return ShotRefusal.OtherWeapon;
        if (shot <= player.LastShot) return ShotRefusal.Repeated;
        if (!(tick >= (f64)_tick - MaxRewind && tick <= _tick + 2)) return ShotRefusal.WrongTick;
        // Half a tick for clocks that aren't quite the same; NextShot counts from the earlier limit, so it doesn't add up.
        if (tick < player.NextShot - 0.5) return ShotRefusal.TooSoon;
        if (player.Ammo <= 0) return ShotRefusal.NoAmmo;
        if (!(Vector3.DistanceSquared(from, player.Eye) <= MaxEyeError * MaxEyeError)) return ShotRefusal.WrongPlace;
        // Nor through a wall next to it.
        return from != player.Eye && physics.RayCastNear(player.Eye, from, LayerMask.Of(CollisionLayer.World)) is not null
            ? ShotRefusal.WrongPlace
            : ShotRefusal.None;
    }

    /// <summary>Moves the bullets up to the start of <paramref name="tick"/>. Call before the tick's physics.</summary>
    public void Tick(u64 tick)
    {
        _tick = tick;
        History.Record(tick, world, physics);
        var bullets = CollectionsMarshal.AsSpan(_bullets);
        for (var i = 0; i < bullets.Length; i++)
            while (bullets[i].Left > 0 && (bullets[i].Speed == 0 || bullets[i].Tick < tick)) Advance(ref bullets[i], tick);
        _bullets.RemoveAll(static bullet => bullet.Left <= 0);
    }

    /// <summary>Flies up to the next tick, and at most until <paramref name="until"/>.</summary>
    private void Advance(ref Bullet bullet, u64 until)
    {
        var end = Math.Min(Math.Floor(bullet.Tick) + 1, until);
        var length = bullet.Speed == 0 ? bullet.Left : Math.Min(bullet.Left, (f32)(end - bullet.Tick) * tickSeconds * bullet.Speed);
        var target = FirstOn(bullet, length, out var distance);
        bullet.Position += bullet.Direction * distance;
        bullet.Left = distance < length || target is not null ? 0 : bullet.Left - length;
        bullet.Tick = end;
        if (target is not null) Damage(target.Entity, bullet.Player, bullet.Damage, bullet.Position);
    }

    /// <summary>The first target on the bullet's way, which ends at walls and at <paramref name="length"/>.</summary>
    private TargetHistory.Track? FirstOn(in Bullet bullet, f32 length, out f32 distance)
    {
        distance = physics.RayCastNear(bullet.Position, bullet.Position + bullet.Direction * length,
            LayerMask.Of(CollisionLayer.World))?.Distance ?? length;
        TargetHistory.Track? first = null;
        foreach (var track in History.Tracks)
        {
            if (!track.TryGet(bullet.Tick, out var pose)) continue;
            if (bullet.Speed > 0)
            {
                // Where it is when the bullet gets there.
                var there = Math.Clamp(Vector3.Dot(pose.Position - bullet.Position, bullet.Direction), 0, length);
                if (!track.TryGet(bullet.Tick + there / bullet.Speed / tickSeconds, out pose)) continue;
            }

            if (!RayCasts.Cast(track.Shape, pose, bullet.Position, bullet.Direction, distance, out var hit, out _)) continue;
            (first, distance) = (track, hit);
        }

        return first;
    }

    private void Damage(EntityId target, ArenaPlayer by, i32 damage, Vector3 at)
    {
        ref var health = ref _health.Edit(target);
        health.Current -= damage;
        Tell(by, (at, damage), static (to, what) => to.Hit(what.at, what.damage));
        if (health.Current > 0) return;

        var broken = _targets.Get(target);
        var where = world.Store<Position>().Get(target).Value;
        History.Forget(target);
        world.DeleteEntity(target);
        by.Points += broken.Points;
        by.Broken++;
        foreach (var player in _players)
        {
            Tell(player, (where, broken.Kind, by.Number, broken.Points), static (to, what) =>
                to.Broken(what.where, what.Kind, what.Number, what.Points));
        }

        TellScores();
    }

    private void TellScores()
    {
        PlayerScore[] scores = [.. _players.Select(player => new PlayerScore(player.Number, player.Points, player.Broken))
            .OrderByDescending(score => score.Points).ThenBy(score => score.Player)];
        foreach (var player in _players) Tell(player, scores, static (to, what) => to.Scores(what));
    }

    private void Tell<T>(ArenaPlayer player, T what, Action<IArenaClient, T> call)
    {
        try
        {
            call(player.Client, what);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogDebug(e, "Player {Player} can't be told", player.Number);
        }
    }
}
