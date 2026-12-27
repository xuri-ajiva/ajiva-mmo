using System.Numerics;
using Engine.Common.Physics;
using Xunit;
using static Tests.Common.Physics.PhysicsWorldTests;

namespace Tests.Common.Physics;

public sealed class PhysicsVolumeTests
{
    /// <summary>One world with a volume of each kind far from the others, and a box in each.</summary>
    [Fact]
    public void Volumes_change_gravity_wind_and_drag_for_what_is_in_them()
    {
        var world = new PhysicsWorld();
        Ground(world);
        world.SetVolumes(
        [
            Volume(0) with { Gravity = new Vector3(0, 5, 0), Priority = 1 },
            Volume(0) with { Gravity = new Vector3(0, -50, 0) }, // same place, but less important
            Volume(12) with { Gravity = Vector3.Zero },
            Volume(24) with { Gravity = Vector3.Zero, Drag = 2, Wind = new Vector3(3, 0, 0) },
            Volume(36) with { Drag = 5 },
        ]);
        var up = Box(0, 4);
        var floating = Box(12, 4);
        var blown = Box(24, 4);
        var sinking = Box(36, 9);
        var outside = Box(-12, 12);

        for (var i = 0; i < 60; i++) world.Step(Dt);

        Assert.Equal(5, world.Get(up).LinearVelocity.Y, 0.1f);
        Assert.Equal(4, world.Get(floating).Origin.Y, 1e-4f);
        Assert.Equal(3 * (1 - MathF.Exp(-2)), world.Get(blown).LinearVelocity.X, 0.05f);
        Assert.Equal(-9.81f / 5, world.Get(sinking).LinearVelocity.Y, 0.05f); // as fast as it sinks in water
        Assert.Equal(-9.81f, world.Get(outside).LinearVelocity.Y, 0.1f);

        // Turning a volume's gravity round wakes what slept on its floor.
        world.SetVolumes([]);
        for (var i = 0; i < 400; i++) world.Step(Dt);
        Assert.Equal(0, world.AwakeCount);
        world.SetVolumes([Volume(12) with { Gravity = new Vector3(0, 5, 0) }]);
        for (var i = 0; i < 30; i++) world.Step(Dt);
        Assert.True(world.Get(floating).LinearVelocity.Y > 2, $"Got {world.Get(floating).LinearVelocity}");
        Assert.Equal(0, world.Get(sinking).LinearVelocity.Y);

        BodyId Box(f32 x, f32 y) => world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = new Vector3(x, y, 0) });

        static PhysicsVolume Volume(f32 x) => new(new RigidTransform(new Vector3(x, 5, 0), Quaternion.Identity), new Vector3(5));
    }

    [Fact]
    public void A_line_crosses_a_turned_box_only_where_it_is()
    {
        var volume = new PhysicsVolume(new RigidTransform(new Vector3(0, 1, 0),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4)), new Vector3(1, 1, 1));
        Assert.True(volume.Crosses(new Vector3(0, 100, 0), new Vector3(0, -100, 0)));
        Assert.True(volume.Crosses(new Vector3(1.3f, 1, 0), new Vector3(1.3f, 1, 0))); // a corner points along X
        Assert.False(volume.Crosses(new Vector3(0.9f, 5, 0.9f), new Vector3(0.9f, -5, 0.9f)));
        Assert.False(volume.Crosses(new Vector3(0, 100, 0), new Vector3(0, 2.1f, 0)));
        Assert.True(volume.Contains(new Vector3(1.3f, 1, 0)) && !volume.Contains(new Vector3(0.9f, 1, 0.9f)));
        Assert.Equal(MathF.Sqrt(2), volume.Bounds.Max.X, 1e-4f);
    }
}
