using System.Diagnostics.Metrics;
using System.Numerics;
using Common.Ecs;
using Common.Physics;
using Common.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Core;
using Server.Common.SpacialPartitioning;
using Server.Core;
using Server.Systems;
using Xunit;

namespace Server.Tests;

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

    private static List<EntityId> Changed(ComponentStore store, u32 version)
    {
        var changed = new List<EntityId>();
        foreach (var id in store.ChangedSince(version)) changed.Add(id);
        return changed;
    }

    private static void AssertNear(f32 expected, f32 actual, string what) =>
        Assert.True(MathF.Abs(expected - actual) < 0.05f, $"{what}: {actual}, expected {expected}");
}
