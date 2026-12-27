using System.Numerics;
using Engine.Common.Physics;
using Xunit;

namespace Tests.Common.Physics;

/// <summary>One course for walking: each test walks or jumps at another part of it.</summary>
public sealed class CharacterTests(ITestOutputHelper output)
{
    private const f32 Dt = 1f / 60;
    private readonly PhysicsWorld _world = Course();

    /// <summary>
    /// Ground at 0, as triangles like a level's. Along +X at z = 0: eight 25 cm steps from x = 5. At z = 10: a 30° ramp, at
    /// z = 20 a 60° one, at z = 30 a 10 cm thin wall, at z = 40 a crate, at z = 50 a 60 cm ledge.
    /// </summary>
    private static PhysicsWorld Course()
    {
        var world = new PhysicsWorld();
        Vector3[] corners = [new(-60, 0, -60), new(60, 0, -60), new(60, 0, 60), new(-60, 0, 60)];
        world.CreateBody(new BodyDesc(new TriangleMeshShape(corners, [0, 2, 1, 0, 3, 2])) { Type = BodyType.Static });
        for (var i = 0; i < 8; i++) Solid(new Vector3(5 + i * 0.5f + 5, (i + 1) * 0.125f, 0), new Vector3(5, (i + 1) * 0.125f, 3));
        Ramp(10, 30);
        Ramp(20, 60);
        Solid(new Vector3(5, 1.5f, 30), new Vector3(0.05f, 1.5f, 3));
        world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = new Vector3(5, 0.5f, 40), StartAsleep = true });
        Solid(new Vector3(10, 0.3f, 50), new Vector3(5, 0.3f, 3));
        world.SetVolumes([new PhysicsVolume(new RigidTransform(new Vector3(0, -20, 0), Quaternion.Identity), new Vector3(500, 1, 500)) { Discards = true }]);
        return world;

        void Solid(Vector3 center, Vector3 half) =>
            world.CreateBody(new BodyDesc(ConvexHull.Box(half)) { Type = BodyType.Static, Position = center });

        // Its upper face starts at x = 5 on the ground.
        void Ramp(f32 z, f32 degrees)
        {
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, degrees * MathF.PI / 180);
            var half = new Vector3(10, 1, 3);
            world.CreateBody(new BodyDesc(ConvexHull.Box(half))
            {
                Type = BodyType.Static, Rotation = turn,
                Position = new Vector3(5, 0, z) - Vector3.Transform(new Vector3(-half.X, half.Y, 0), turn),
            });
        }
    }

    private Character At(f32 x, f32 y, f32 z)
    {
        var character = new Character(new Vector3(x, y, z));
        Walk(character, Vector3.Zero, 0.5f);
        return character;
    }

    private void Walk(Character character, Vector3 speed, f32 seconds, Action? each = null, f32 dt = Dt)
    {
        for (var t = 0f; t < seconds - dt / 2; t += dt)
        {
            character.Step(_world, speed, false, dt);
            each?.Invoke();
        }
    }

    [Theory]
    [InlineData(1f / 60)]
    [InlineData(1f / 500)]
    [InlineData(0.1f)]
    public void Walks_up_and_down_stairs_and_slopes(f32 dt)
    {
        var stairs = At(3, 0.1f, 0);
        Assert.True(stairs.IsGrounded);
        Walk(stairs, new Vector3(4, 0, 0), 2, () => Assert.True(stairs.IsGrounded, $"at {stairs.Feet}"), dt);
        Assert.Equal(2, stairs.Feet.Y, 0.01f);
        Assert.Equal(11, stairs.Feet.X, 0.25f);
        Walk(stairs, new Vector3(-4, 0, 0), 2.2f, () => Assert.True(stairs.IsGrounded, $"at {stairs.Feet}"), dt);
        Assert.Equal(0, stairs.Feet.Y, 0.01f);

        var ramp = At(3, 0, 10);
        Walk(ramp, new Vector3(4, 0, 0), 2, () => Assert.True(ramp.IsGrounded, $"at {ramp.Feet}"), dt);
        Assert.Equal((ramp.Feet.X - 5) * MathF.Tan(MathF.PI / 6), ramp.Feet.Y, 0.02f);
        Assert.True(ramp.Feet.X > 10, $"Got {ramp.Feet}");
        var high = ramp.Feet;
        Walk(ramp, Vector3.Zero, 1);
        Assert.True(Vector3.Distance(high, ramp.Feet) < 0.15f, "standing on a slope doesn't slide");
        Walk(ramp, new Vector3(-4, 0, 0), 1, () => Assert.True(ramp.IsGrounded, $"at {ramp.Feet}"), dt);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(60)]
    public void Stops_at_walls_ledges_crates_and_steep_slopes(f32 speed)
    {
        var steep = At(3, 0, 20);
        var wall = At(3, 0, 30);
        var crate = At(3, 0, 40);
        var ledge = At(3, 0, 50);
        foreach (var character in (Character[])[steep, wall, crate, ledge]) Walk(character, new Vector3(speed, 0, 0), 2, dt: 0.05f);
        output.WriteLine($"steep {steep.Feet}, wall {wall.Feet}, crate {crate.Feet}, ledge {ledge.Feet}");

        Assert.InRange(steep.Feet.X, 4, 5.4f);
        Assert.Equal(0, steep.Feet.Y, 0.01f);
        Assert.Equal(4.95f - 0.3f, wall.Feet.X, 0.02f);
        Assert.Equal(4.5f - 0.3f, crate.Feet.X, 0.05f);
        Assert.Equal(5 - 0.3f, ledge.Feet.X, 0.02f);

        // Slides along the wall instead of sticking to it.
        Walk(wall, new Vector3(3, 0, 3), 0.5f);
        Assert.True(wall.Feet.Z > 31, $"Got {wall.Feet}");
    }

    [Fact]
    public void Jumps_onto_things_and_returns_when_it_falls_out_of_the_level()
    {
        var jumper = At(4, 0, 50);
        jumper.Step(_world, new Vector3(4, 0, 0), true, Dt);
        var top = 0f;
        Walk(jumper, new Vector3(4, 0, 0), 1, () => top = MathF.Max(top, jumper.Feet.Y));
        Assert.Equal(1.1f, top, 0.1f);
        Assert.True(jumper.IsGrounded);
        Assert.Equal(0.6f, jumper.Feet.Y, 0.01f);

        var lost = At(-58, 0, 0);
        Walk(lost, new Vector3(-4, 0, 0), 1);
        Assert.False(lost.IsGrounded);
        Walk(lost, Vector3.Zero, 3);
        Assert.True(lost.IsGrounded);
        Assert.InRange(lost.Feet.X, -60.3f, -59);
    }

    [Fact]
    public void Walking_into_a_dynamic_crate_pushes_it()
    {
        var box = _world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f)))
        {
            Type = BodyType.Dynamic,
            Position = new Vector3(5, 0.5f, -20),
            Material = SurfaceMaterials.Get(SurfaceMaterial.Wood),
        });
        for (var i = 0; i < 40; i++) _world.Step(Dt);
        var startX = _world.Get(box).Transform.Position.X;

        var walker = At(3, 0, -20);
        for (var i = 0; i < 60; i++)
        {
            walker.Step(_world, new Vector3(4.5f, 0, 0), false, Dt);
            _world.Step(Dt);
        }

        Assert.True(_world.Get(box).Transform.Position.X > startX + 0.5f,
            $"Expected crate to be pushed forward from {startX}, got {_world.Get(box).Transform.Position.X}");
    }
}
