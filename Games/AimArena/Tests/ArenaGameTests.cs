using System.Numerics;
using AimArena.Server;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.GameServer;
using Tests.Server.Scenes;
using Xunit;

namespace AimArena.Tests;

public sealed class ArenaGameTests
{
    private const f32 Dt = 0.02f;
    private const u64 MaxLead = 10; // as the game client's physics
    private static readonly Vector3 Eye = new(40, 1.65f, 22);
    private static readonly SpacialGridInfo Grid = new(new ChunkCoord(32, 32, 32, 1));

    /// <summary>Remembers what the server told a player.</summary>
    private sealed class Told : IArenaClient
    {
        public readonly List<(Vector3 At, i32 Damage)> Hits = [];
        public readonly List<(i32 By, i32 Points)> Breaks = [];
        public readonly List<(i32 Player, u32 Shot)> Shots = [];
        public (Weapon Weapon, i32 Ammo, u32 After) Has;
        public PlayerScore[] Board = [];

        public void Welcome(i32 you, Vector3 feet, f32 yaw) { }
        public void Loadout(Weapon weapon, i32 ammo, u32 after) => Has = (weapon, ammo, after);
        public void Shot(i32 player, Weapon weapon, u32 shot, Vector3 from, Vector3 aim) => Shots.Add((player, shot));
        public void Hit(Vector3 at, i32 damage) => Hits.Add((at, damage));
        public void Broken(Vector3 at, TargetKind kind, i32 by, i32 points) => Breaks.Add((by, points));
        public void Scores(ReadOnlySpan<PlayerScore> scores) => Board = scores.ToArray();
    }

    private readonly SceneWorker _worker;
    private readonly LevelColliderSet _level;
    private readonly ArenaGame _game;
    private u64 _tick = 1;

    public ArenaGameTests()
    {
        // Two halves that push to different sides, as the arena's.
        _level = new LevelColliderSet(
            [new StaticCollider(ConvexHull.Box(new Vector3(2, 5, 0.5f)), new RigidTransform(new Vector3(30, 2, 30), Quaternion.Identity), PhysicsMaterial.Default, "wall")], 0, 0)
        {
            Volumes =
            [
                new PhysicsVolume(new RigidTransform(new Vector3(40, 25, 40), Quaternion.Identity), new Vector3(24, 15, 12)) { Gravity = new Vector3(5, -5, 0), Drag = 0.8f },
                new PhysicsVolume(new RigidTransform(new Vector3(40, -10, 40), Quaternion.Identity), new Vector3(24, 20, 12)) { Gravity = new Vector3(-5, -5, 0), Drag = 0.8f },
            ],
        };
        _worker = new SceneWorker(0, new HyperAreaCoord(new ChunkCoord(0, -4, 0, 0), new ChunkExtent(4, 8, 4, 1)), Grid, _level);
        _game = new ArenaGame(_worker.World, _worker.Physics.Physics, Dt, NullLogger.Instance);
    }

    private EntityId Target(Vector3 at, i32 health = 100, i32 points = 10, BodyType type = BodyType.Dynamic)
    {
        var target = _worker.SpawnBox(at, new Vector3(0.4f), type);
        _worker.World.Store<Health>().Set(target, new Health { Current = health, Max = health });
        _worker.World.Store<ArenaTarget>().Set(target, new ArenaTarget { Points = points });
        return target;
    }

    private (ArenaPlayer Player, Told Told) Join(Weapon weapon)
    {
        var told = new Told();
        var player = _game.Join(told, Eye, 0);
        player.Eye = Eye;
        _game.Give(player, weapon);
        return (player, told);
    }

    private void Tick(i32 ticks = 1)
    {
        for (; ticks > 0; ticks--)
        {
            _game.Tick(_tick++);
            _worker.Physics.Step(Dt);
        }
    }

    [Fact]
    public void The_last_hit_gets_the_points_and_everyone_hears_of_it()
    {
        Target(Eye + new Vector3(0, 0, 10), health: 100, points: 25, type: BodyType.Kinematic);
        Tick(3);
        var (first, _) = Join(Weapon.Rifle);
        var (thief, thiefTold) = Join(Weapon.Rifle);
        u32 shot = 0;
        for (; shot < 4; Tick(5)) Assert.Equal(ShotRefusal.None, _game.Fire(first, _tick, Weapon.Rifle, ++shot, Eye, Vector3.UnitZ));
        Tick(5);
        Assert.Empty(thiefTold.Breaks);
        Assert.Equal(ShotRefusal.None, _game.Fire(thief, _tick, Weapon.Rifle, 1, Eye, Vector3.UnitZ));
        Tick(8);

        Assert.Equal((thief.Number, 25), Assert.Single(thiefTold.Breaks));
        Assert.Equal([new PlayerScore(thief.Number, 25, 1), new PlayerScore(first.Number, 0, 0)], thiefTold.Board);
        Assert.Equal([1u, 2, 3, 4], thiefTold.Shots.Select(heard => heard.Shot));
        Assert.Equal(0, _game.BulletCount);
    }

    [Fact]
    public void Bullets_take_their_time_and_stop_at_walls_and_the_beam_needs_a_second()
    {
        var target = Target(new Vector3(30, 1.65f, 40), type: BodyType.Kinematic);
        var open = Target(Eye + new Vector3(0, 0, 45), type: BodyType.Kinematic);
        Tick(3);
        var (player, told) = Join(Weapon.Pistol);

        // 45 m at 90 m/s.
        _game.Fire(player, _tick, Weapon.Pistol, 1, Eye, Vector3.UnitZ);
        Tick(23);
        Assert.Empty(told.Hits);
        Tick(4);
        Assert.Single(told.Hits);

        player.Eye = new Vector3(30, 1.65f, 22);
        _game.Fire(player, _tick, Weapon.Pistol, 2, player.Eye, Vector3.UnitZ);
        Tick(20);
        Assert.Single(told.Hits);
        Assert.Equal(100, _worker.World.Store<Health>().Get(target).Current);

        player.Eye = Eye;
        _game.Give(player, Weapon.Beam);
        _worker.World.Store<Health>().Edit(open).Current = 100;
        u32 shot = 2;
        for (; told.Breaks.Count == 0 && shot < 100; Tick()) _game.Fire(player, _tick, Weapon.Beam, ++shot, Eye, Vector3.UnitZ);
        Assert.Equal(50u, shot - 2);
    }

    [Fact]
    public void Shots_the_player_could_not_fire_do_not_count()
    {
        Tick(200);
        var (player, _) = Join(Weapon.Sniper);
        var stats = WeaponStats.Of(Weapon.Sniper);
        Assert.Equal(ShotRefusal.OtherWeapon, Fire(1, _tick, weapon: Weapon.Beam));
        Assert.Equal(ShotRefusal.WrongTick, Fire(1, _tick - ArenaGame.MaxRewind - 5));
        Assert.Equal(ShotRefusal.WrongTick, Fire(1, _tick + 10));
        Assert.Equal(ShotRefusal.WrongTick, Fire(1, f64.NaN));
        Assert.Equal(ShotRefusal.WrongPlace, Fire(1, _tick, Eye + new Vector3(5, 0, 0)));
        Assert.Equal(ShotRefusal.Malformed, Fire(1, _tick, aim: Vector3.Zero));
        Assert.Equal(ShotRefusal.Malformed, Fire(1, _tick, aim: new Vector3(f32.NaN, 0, 1)));
        Assert.Equal(ShotRefusal.None, Fire(1, _tick - 90));
        Assert.Equal(ShotRefusal.Repeated, Fire(1, _tick));

        // Ticks that are all still in reach don't allow more shots than the time between them.
        Assert.Equal(ShotRefusal.TooSoon, Fire(2, _tick - 40));
        Assert.Equal(ShotRefusal.None, Fire(2, _tick - 90.0 + stats.Interval));
        Assert.Equal(ShotRefusal.TooSoon, Fire(3, _tick));
        for (var shot = 3u; shot <= stats.Ammo; shot++)
        {
            Tick(stats.Interval);
            Assert.Equal(ShotRefusal.None, Fire(shot, _tick));
        }

        Tick(stats.Interval);
        Assert.Equal(ShotRefusal.NoAmmo, Fire((u32)stats.Ammo + 1, _tick));

        ShotRefusal Fire(u32 shot, f64 tick, Vector3? from = null, Vector3? aim = null, Weapon weapon = Weapon.Sniper) =>
            _game.Fire(player, tick, weapon, shot, from ?? Eye, aim ?? Vector3.UnitZ);
    }

    /// <summary>
    /// The player sees targets fall a while late, aims at what it sees, and the server hears of that late too. With the
    /// tick it saw that hits; as if it had seen the server's own tick it misses.
    /// </summary>
    [Theory]
    [InlineData(0, Weapon.Sniper, true)]
    [InlineData(5, Weapon.Pistol, true)]
    [InlineData(25, Weapon.Sniper, true)] // one second there and back
    [InlineData(25, Weapon.Pistol, true)]
    [InlineData(50, Weapon.Sniper, true)] // one second each way
    [InlineData(50, Weapon.Pistol, true)]
    [InlineData(25, Weapon.Sniper, false)]
    public void What_a_player_aims_at_is_hit_however_late_it_is(i32 delay, Weapon weapon, bool tellsTick)
    {
        var client = new SceneClient(Grid, _level);
        client.Physics.SetStaticWorld(_level.Colliders, _level.Volumes, _level.Matrix);
        var lead = new StateLead(MaxLead);
        var toClient = new Queue<(u64 Due, u64 State, List<Action> Deliver)>();
        var toServer = new Queue<(u64 Due, Action Deliver)>();
        var (player, told) = Join(weapon);
        var stats = WeaponStats.Of(weapon);
        var random = new Random(4);
        u32 shots = 0;
        u64 newest = 0;
        f64 next = 0;
        var before = new Dictionary<EntityId, Vector3>(); // velocities

        for (var step = 0; step < 1500; step++)
        {
            if (step % 25 == 0) Target(new Vector3(34 + 6 * random.NextSingle(), 28, 36 + 8 * random.NextSingle()), health: 1000);
            if (step % 100 == 0) _game.Give(player, weapon);
            foreach (var target in _worker.World.Query(_worker.World.Store<ArenaTarget>()))
                if (_worker.World.Position.Get(target).Value.Y < -16) _worker.World.DeleteEntity(target);

            while (toServer.TryPeek(out var call) && call.Due <= _tick) toServer.Dequeue().Deliver();
            _game.Tick(_tick);
            toClient.Enqueue((_tick + (u64)delay, _tick, client.Send(_worker, _worker.World.UpdateGrid())));
            _worker.Physics.Step(Dt);

            // The client, which is at the same tick.
            while (toClient.TryPeek(out var update) && update.Due <= _tick)
            {
                foreach (var deliver in toClient.Dequeue().Deliver) deliver();
                if (update.Deliver.Count > 0) newest = update.State;
            }

            client.Physics.Lead = lead.Take(newest, _tick) * Dt;
            client.Physics.StepAll(Dt);
            client.Physics.Lead = 0;

            // It has stepped to the start of the next tick.
            var shown = _tick + 1 - (f64)lead.Behind;
            if (shown >= next && TryAim(client, stats, before, out var aim))
            {
                next = shown + stats.Interval;
                var (shot, tick) = (++shots, shown);
                toServer.Enqueue((_tick + 1 + (u64)delay, () => Assert.Equal(ShotRefusal.None,
                    _game.Fire(player, tellsTick ? tick : _tick, weapon, shot, Eye, aim))));
            }

            before.Clear();
            foreach (var target in client.World.Query(client.World.Store<ArenaTarget>()))
                if (client.Visible(target)) before[target] = client.World.Store<Velocity>().Get(target).Linear;
            _tick++;
        }

        var share = told.Hits.Count / (f64)(shots - toServer.Count);
        TestContext.Current.TestOutputHelper?.WriteLine($"{delay} ticks, {weapon}: {told.Hits.Count} of {shots} shots hit, {lead.Behind} ticks behind");
        Assert.True(shots > 15, $"only {shots} shots");
        if (tellsTick) Assert.True(share > 0.9, $"{share:P0} hit");
        else Assert.True(share < 0.5, $"{share:P0} hit");
    }

    /// <summary>Aims where a target will be when a bullet gets there, going by its velocity and how that changes.</summary>
    private static bool TryAim(SceneClient client, WeaponStats stats, Dictionary<EntityId, Vector3> before, out Vector3 aim)
    {
        aim = default;
        foreach (var target in client.World.Query(client.World.Store<ArenaTarget>()))
        {
            if (!client.Visible(target) || !before.TryGetValue(target, out var last)) continue;
            var at = client.World.Store<Position>().Get(target).Value;
            if (at.Y is < 0 or > 18) continue;
            if (stats.Speed > 0)
            {
                var velocity = client.World.Store<Velocity>().Get(target).Linear;
                var flight = Vector3.Distance(at, Eye) / stats.Speed;
                at += velocity * flight + (velocity - last) / Dt * (flight * flight / 2);
            }

            aim = Vector3.Normalize(at - Eye);
            return true;
        }

        return false;
    }
}
