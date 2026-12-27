using System.Diagnostics.Metrics;
using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core;
using Engine.Server.Core.SpacialPartitioning;
using Engine.Server.GameServer;
using Engine.Server.GameServer.Systems;
using Xunit;

namespace Tests.Server;

public sealed class PhysicsSystemTests
{
    private const f32 Dt = 0.05f; // the server's 20 ticks a second

    /// <summary>
    /// One scene, one world: crates fall onto the ground and onto a static box (quietly while nothing happens), go to
    /// sleep and stop changing; then
    /// edits by others (teleport, new velocity), deletion and removing the body each reach physics.
    /// </summary>
    [Fact]
    public void Bodies_follow_the_ecs_and_stop_sending_when_asleep()
    {
        const i32 chunk = 16;
        var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
        var world = new NServerEcs(new ServerMetrics(metrics));
        var grid = new SpacialGridInfo(new ChunkCoord(chunk, chunk, chunk, 1));
        world.Reset(grid);
        var physics = new PhysicsSystem(world, new GameServerInstanceConfig
        {
            GridInfo = grid,
            InitialRegion = new RegionAssignment(new ServerId(1),
                new HyperAreaCoord(new ChunkCoord(0, 0, 0, 0), new ChunkExtent(4, 4, 4, 1)), 0),
        }, NullLogger<PhysicsSystem>.Instance);
        var crate = new RigidBody
        {
            Type = BodyType.Dynamic, Shape = ColliderShape.Box, Size = new Vector3(0.5f), Material = SurfaceMaterial.Wood,
        };

        var dropped = Spawn(new Vector3(10, 5, 10), crate);
        var big = Spawn(new Vector3(20, 5, 10), crate, scale: 2);
        var ball = Spawn(new Vector3(30, 5, 10), crate with { Shape = ColliderShape.Sphere, Size = new Vector3(0.5f, 0, 0) });
        Spawn(new Vector3(40, 0.5f, 10), crate with { Type = BodyType.Static });
        var stacked = Spawn(new Vector3(40, 3, 10), crate, spin: new Vector3(0, 2, 0));
        var drifting = Spawn(new Vector3(50, 5, 10), null, new Vector3(1, 0, 0));

        // Falling inside its chunk, before it hits anything, a crate moves quietly: clients work that out themselves.
        physics.Step(Dt);
        var falling = world.CloseVersion();
        for (var tick = 0; tick < 5; tick++) physics.Step(Dt);
        Assert.True(Y(dropped) < 5);
        Assert.DoesNotContain(dropped, Changed(world.Position, falling));
        Assert.DoesNotContain(dropped, Changed(world.Velocity, falling));

        for (var tick = 0; tick < 74; tick++) physics.Step(Dt);

        AssertNear(0.5f, Y(dropped), "crate on the ground");
        AssertNear(1, Y(big), "crate of scale 2");
        AssertNear(0.5f, Y(ball), "ball");
        AssertNear(1.5f, Y(stacked), "crate on the static box");
        Assert.Equal(new Vector3(50, 5, 10), world.Position.Get(drifting).Value); // not physics' business
        Assert.Equal(0, physics.Physics.AwakeCount);

        var asleep = world.CloseVersion();
        physics.Step(Dt);
        new FreeMotionSystem(world).Step(Dt); // moves the drifting entity, never a body
        Assert.Equal([drifting], Changed(world.Position, asleep));
        Assert.Empty(Changed(world.Velocity, asleep));

        // A teleport wakes the body where it lands; a new velocity throws one up; deleting one and taking the
        // RigidBody off another removes their bodies.
        world.Position.Set(dropped, new Position(new Vector3(10, 4, 10)));
        world.Velocity.Set(big, new Velocity { Linear = new Vector3(0, 5, 0) });
        Assert.True(world.DeleteEntity(ball));
        world.RigidBody.Remove(stacked);
        var bodies = physics.Physics.BodyCount;
        for (var tick = 0; tick < 4; tick++) physics.Step(Dt);

        Assert.InRange(Y(dropped), 3, 3.99f);
        Assert.True(world.Velocity.Get(dropped).Linear.Y < -1);
        Assert.True(Y(big) > 1.5f);
        Assert.Equal(bodies - 2, physics.Physics.BodyCount);
        Assert.False(world.PhysicsBody.Has(stacked));
        Assert.True(world.IsAlive(stacked));

        return;

        EntityId Spawn(Vector3 at, RigidBody? body, Vector3 drift = default, f32 scale = 1, Vector3 spin = default)
        {
            var id = world.CreateEntity(world.GroupAt(at));
            world.Position.Set(id, new Position(at));
            world.Rotation.Set(id, new Rotation(Quaternion.Identity));
            world.Scale.Set(id, new Scale { Value = new Vector3(scale) });
            if (drift != default || spin != default)
                world.Velocity.Set(id, new Velocity { Linear = drift, Angular = spin });
            if (body is { } b) world.RigidBody.Set(id, b);
            world.Place(id);
            return id;
        }

        f32 Y(EntityId id) => world.Position.Get(id).Value.Y;
    }

    /// <summary>A sleeping crate follows whoever holds it, falls once nobody does any more, and can be thrown.</summary>
    [Fact]
    public void A_held_body_follows_until_the_hold_ends()
    {
        var grid = new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1));
        var worker = new Scenes.SceneWorker(0, new HyperAreaCoord(new ChunkCoord(-10, -10, -10, 0), new ChunkExtent(20, 20, 20, 1)), grid,
            new LevelColliderSet([], 0, 0));
        var (world, grips) = (worker.World, worker.World.Grips);
        var crate = worker.SpawnBox(new Vector3(0, 5, 0), new Vector3(0.5f), BodyType.Dynamic);
        world.Velocity.Set(crate, new Velocity { Resting = true });
        var wall = worker.SpawnBox(new Vector3(20, 5, 0), new Vector3(0.5f), BodyType.Static);
        var mirror = worker.SpawnBox(new Vector3(40, 5, 0), new Vector3(0.5f), BodyType.Dynamic);
        world.Mirrors.Add(mirror);

        var target = new Vector3(3, 8, 0);
        for (var tick = 0; tick < 40; tick++)
        {
            foreach (var entity in new[] { crate, wall, mirror }) grips.Hold(entity, target);
            worker.Physics.Step(Dt);
        }

        Assert.InRange(Vector3.Distance(target, world.Position.Get(crate).Value), 0, 0.1f);
        Assert.Equal(new Vector3(20, 5, 0), world.Position.Get(wall).Value);
        Assert.True(Vector3.Distance(target, world.Position.Get(mirror).Value) > 10);

        for (var tick = 0; tick < 20; tick++) worker.Physics.Step(Dt); // nobody renews it: half a second later it falls
        Assert.True(world.Position.Get(crate).Value.Y < target.Y - 0.5f);

        grips.Throw(crate, new Vector3(1000, 0, 0));
        worker.Physics.Step(Dt);
        Assert.InRange(world.Velocity.Get(crate).Linear.X, 40, 50);
        grips.Hold(crate, new Vector3(f32.NaN));
        worker.Physics.Step(Dt);
        Assert.True(f32.IsFinite(world.Position.Get(crate).Value.X));
    }

    /// <summary>
    /// Entities whose body enters a deleting volume, or passes through it within a tick, are deleted. A mirror is its
    /// owner's to delete, and a player's body is kinematic, so both stay.
    /// </summary>
    [Fact]
    public void What_falls_into_a_deleting_volume_is_deleted()
    {
        var grid = new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1));
        var worker = new Scenes.SceneWorker(0, new HyperAreaCoord(new ChunkCoord(-10, -10, -10, 0), new ChunkExtent(20, 20, 20, 1)), grid,
            new LevelColliderSet([], 0, 0)
            {
                Volumes = [new PhysicsVolume(new RigidTransform(new Vector3(0, -20, 0), Quaternion.Identity), new Vector3(50, 0.5f, 50)) { Discards = true }],
            });
        var falling = worker.SpawnBox(new Vector3(0, 0, 0), new Vector3(0.5f), BodyType.Dynamic);
        var fast = worker.SpawnBox(new Vector3(10, 0, 0), new Vector3(0.5f), BodyType.Dynamic);
        worker.World.Velocity.Set(fast, new Velocity { Linear = new Vector3(0, -300, 0) }); // 15 m a tick
        var mirror = worker.SpawnBox(new Vector3(20, 0, 0), new Vector3(0.5f), BodyType.Dynamic);
        worker.World.Mirrors.Add(mirror);
        var player = worker.SpawnBox(new Vector3(30, -20, 0), new Vector3(0.5f), BodyType.Kinematic);
        var beside = worker.SpawnBox(new Vector3(60, 0, 0), new Vector3(0.5f), BodyType.Dynamic);

        for (var tick = 0; tick < 2; tick++) worker.Physics.Step(Dt);
        Assert.Equal((true, false), (worker.World.IsAlive(falling), worker.World.IsAlive(fast)));
        for (var tick = 0; tick < 48; tick++) worker.Physics.Step(Dt);

        Assert.Equal((false, true, true, true), (worker.World.IsAlive(falling), worker.World.IsAlive(mirror),
            worker.World.IsAlive(player), worker.World.IsAlive(beside)));
        Assert.Equal(3, worker.Physics.Physics.BodyCount);
    }

    /// <summary>
    /// Switching or reloading a level swaps static colliders immediately on the next tick, keeps entities when
    /// <c>clearEntities</c> is false, and clears owned entities (leaving mirrors alone) when true.
    /// </summary>
    [Fact]
    public void Switching_level_can_keep_or_clear_owned_entities_while_keeping_mirrors()
    {
        var grid = new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1));
        var worker = new Scenes.SceneWorker(0, new HyperAreaCoord(new ChunkCoord(-10, -10, -10, 0), new ChunkExtent(20, 20, 20, 1)), grid,
            new LevelColliderSet([], 0, 0));
        var owned = worker.SpawnBox(new Vector3(0, 2, 0), new Vector3(0.5f), BodyType.Dynamic);
        var mirror = worker.SpawnBox(new Vector3(4, 2, 0), new Vector3(0.5f), BodyType.Dynamic);
        worker.World.Mirrors.Add(mirror);
        worker.Physics.Step(Dt);

        var rev1 = new LevelColliderSet([], 0, Revision: 1);
        worker.Physics.UseLevel(rev1, "demo", clearEntities: false);
        worker.Physics.Step(Dt);
        Assert.Equal(1u, worker.Physics.Level?.Revision);
        Assert.True(worker.World.IsAlive(owned));
        Assert.True(worker.World.IsAlive(mirror));

        var rev2 = new LevelColliderSet([], 0, Revision: 2);
        worker.Physics.UseLevel(rev2, "other", clearEntities: true);
        worker.Physics.Step(Dt);
        Assert.Equal(2u, worker.Physics.Level?.Revision);
        Assert.False(worker.World.IsAlive(owned));
        Assert.True(worker.World.IsAlive(mirror));
    }

    /// <summary>
    /// Every worker spawns the level's entities that are in its region, and a new revision replaces them only if it
    /// changed them.
    /// </summary>
    [Fact]
    public void A_level_brings_its_entities_to_the_worker_that_owns_their_place()
    {
        var grid = new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1));
        var ground = new LevelColliderSet([
            new StaticCollider(ConvexHull.Box(new Vector3(50, 1, 50)), new RigidTransform(new Vector3(0, -1, 0), Quaternion.Identity),
                SurfaceMaterials.Get(SurfaceMaterial.Stone), "ground"),
        ], 0, 0);
        var east = new Scenes.SceneWorker(0, new HyperAreaCoord(new ChunkCoord(0, -10, -10, 0), new ChunkExtent(10, 20, 20, 1)), grid, ground);
        var west = new Scenes.SceneWorker(1, new HyperAreaCoord(new ChunkCoord(-10, -10, -10, 0), new ChunkExtent(10, 20, 20, 1)), grid, ground);

        // Three crates in the east, two of which are in each other, and one in the west.
        var level = Level(1, new Vector3(5, 0.5f, 0), new Vector3(5.4f, 0.5f, 0), new Vector3(9, 0.5f, 0), new Vector3(-5, 0.5f, 0));
        foreach (var worker in (Scenes.SceneWorker[])[east, west])
        {
            worker.Physics.UseLevel(ground, entities: level);
            for (var tick = 0; tick < 20; tick++) worker.Physics.Step(Dt);
        }

        Assert.Equal([5, 5.4f, 9], Places(east));
        Assert.Equal([-5], Places(west));
        Assert.Equal(0, east.Physics.Physics.AwakeCount); // they rest, although two overlap

        // Once something touches one of the two, both come apart; the third stays asleep.
        var crates = Crates(east);
        east.World.Velocity.Set(crates[0], new Velocity { Linear = new Vector3(0, 0, 0.5f) });
        for (var tick = 0; tick < 60; tick++) east.Physics.Step(Dt);
        var places = Places(east);
        Assert.True(places[1] - places[0] > 0.95f, $"still in each other: {places[0]} and {places[1]}");
        Assert.Equal(9, places[2]);

        // The same content again leaves them where they were pushed; other content starts over.
        east.Physics.UseLevel(ground, entities: level with { Spawns = [.. level.Spawns] });
        east.Physics.Step(Dt);
        Assert.All(places.Zip(Places(east)), pair => AssertNear(pair.First, pair.Second, "crate"));
        east.Physics.UseLevel(ground, entities: Level(2, new Vector3(7, 0.5f, 0)));
        east.Physics.Step(Dt);
        Assert.Equal([7], Places(east));

        static List<EntityId> Crates(Scenes.SceneWorker worker)
        {
            List<EntityId> crates = [];
            foreach (var entity in worker.World.Query(worker.World.RigidBody)) crates.Add(entity);
            return [.. crates.OrderBy(entity => worker.World.Position.Get(entity).Value.X)];
        }

        static f32[] Places(Scenes.SceneWorker worker) => [.. Crates(worker).Select(entity => worker.World.Position.Get(entity).Value.X)];

        static LevelEntities Level(u8 content, params Vector3[] places)
        {
            PrefabComponent[] crate =
            [
                PrefabComponent.Of(new RigidBody
                {
                    Type = BodyType.Dynamic, Shape = ColliderShape.Box, Size = new Vector3(0.5f), Material = SurfaceMaterial.Wood,
                }),
                PrefabComponent.Of(new Velocity { Resting = true }),
            ];
            var prefab = new PrefabData([new PrefabEntity(-1, crate)]);
            return new LevelEntities(
                [.. places.Select(at => (new LevelSpawn("Crate", default, at, Quaternion.Identity, Vector3.One, []), prefab))],
                new HashSet<BlobHash> { BlobHash.Compute([content]) }, new HashSet<AssetId>(), []);
        }
    }

    /// <summary>
    /// A prefab across a border is whole after a level switch that clears the world, although the workers are done
    /// loading at different times.
    /// </summary>
    [Fact]
    public void A_prefab_across_a_border_is_whole_whoever_loads_first()
    {
        var grid = new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1));
        var nothing = new LevelColliderSet([], 0, 0);
        var east = new Scenes.SceneWorker(0, new HyperAreaCoord(new ChunkCoord(0, -10, -10, 0), new ChunkExtent(10, 20, 20, 1)), grid, nothing);
        var west = new Scenes.SceneWorker(1, new HyperAreaCoord(new ChunkCoord(-10, -10, -10, 0), new ChunkExtent(10, 20, 20, 1)), grid, nothing);
        var prefab = new PrefabData([Stone(-1, 0), Stone(0, 1.9f), Stone(0, -1.9f)]);
        var level = new LevelEntities([(new LevelSpawn("Fountain", default, Vector3.Zero, Quaternion.Identity, Vector3.One, []), prefab)],
            new HashSet<BlobHash> { BlobHash.Compute([1]) }, new HashSet<AssetId>(), []);

        foreach (var worker in (Scenes.SceneWorker[])[east, west, west, east])
        {
            worker.Physics.UseLevel(nothing, clearEntities: true, entities: level);
            worker.Physics.Step(Dt);
        }

        Assert.Equal([0, 1.9f], Places(east));
        Assert.Equal([-1.9f], Places(west));
        Assert.Empty(east.World.Strays);

        static PrefabEntity Stone(i32 parent, f32 x) => new(parent, [PrefabComponent.Of(new Position(new Vector3(x, 0, 0)))]);

        static IEnumerable<f32> Places(Scenes.SceneWorker worker)
        {
            List<f32> places = [];
            foreach (var entity in worker.World.Query(worker.World.Position)) places.Add(worker.World.Position.Get(entity).Value.X);
            return places.Order();
        }
    }

    private static List<EntityId> Changed(ComponentStore store, u32 version)
    {
        var changed = new List<EntityId>();
        foreach (var id in store.ChangedSince(version)) changed.Add(id);
        return changed;
    }

    private static void AssertNear(f32 expected, f32 actual, string what) =>
        Assert.True(MathF.Abs(expected - actual) < 0.05f, $"{what}: {actual}, expected {expected}");
}
