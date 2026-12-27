using System.Diagnostics;
using System.Numerics;
using Engine.Common.Physics;
using Xunit;
using static Tests.Common.Physics.ShapeAndContactTests;

namespace Tests.Common.Physics;

/// <summary>
/// Short simulations that always run. Several bodies share a world where they don't touch, so one world checks many
/// cases. Heavier scenes are in <see cref="PhysicsSceneTests"/>, which only run when asked for.
/// </summary>
public sealed class PhysicsWorldTests
{
    internal const f32 Dt = 1f / 60;

    [Fact]
    public void ShapesComeToRestAndSleep()
    {
        var world = new PhysicsWorld();
        Ground(world);
        var box = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = new Vector3(0, 2, 0) });
        var sphere = world.CreateBody(new BodyDesc(new SphereShape(0.5f)) { Position = new Vector3(4, 1, 0) });
        var capsule = world.CreateBody(new BodyDesc(new CapsuleShape(0.5f, 0.25f))
        {
            Position = new Vector3(-4, 1, 0),
            Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2),
        });
        var tilted = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f)))
        {
            Position = new Vector3(0, 2, 4),
            Rotation = Quaternion.CreateFromYawPitchRoll(0.3f, 0.4f, 0.5f),
        });

        Run(world, 4);

        Assert.Equal(0.5f, world.Get(box).Origin.Y, 0.02f);
        Assert.Equal(0.5f, world.Get(sphere).Origin.Y, 0.02f);
        Assert.Equal(0.25f, world.Get(capsule).Origin.Y, 0.02f);
        Assert.Equal(0.5f, world.Get(tilted).Origin.Y, 0.03f); // landed on a corner, toppled onto a face
        Assert.Equal(0, world.AwakeCount);

        // A push wakes it, it is reported, and it settles and sleeps again.
        world.ApplyLinearImpulse(box, new Vector3(0, 3000, 0), world.Get(box).Center);
        world.Step(Dt);
        Assert.Contains(box, world.WokeUp.ToArray());
        Assert.True(world.Get(box).IsAwake);
        var slept = false;
        for (var i = 0; i < 300 && !slept; i++)
        {
            world.Step(Dt);
            slept = world.FellAsleep.Contains(box);
        }

        Assert.True(slept, "the box fell asleep again");
        Assert.Equal(0.5f, world.Get(box).Origin.Y, 0.02f);
    }

    [Fact]
    public void StackOfTenStandsAndSleeps()
    {
        var world = new PhysicsWorld();
        Ground(world);
        var boxes = new BodyId[10];
        for (var i = 0; i < boxes.Length; i++)
            boxes[i] = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = new Vector3(0, 0.5f + i, 0) });

        Run(world, 5);

        var top = world.Get(boxes[^1]).Origin;
        AssertNear(new Vector3(0, 9.5f, 0), top, 0.05f, "top of the stack");
        Assert.Equal(0, world.AwakeCount);
    }

    [Fact]
    public void FastBodiesDontPassThroughAndBouncesFollowRestitution()
    {
        var world = new PhysicsWorld(new PhysicsSettings { Gravity = Vector3.Zero });
        world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.05f, 2, 2))) { Type = BodyType.Static, Position = new Vector3(5, 0, 0) });
        var bullet = world.CreateBody(new BodyDesc(new SphereShape(0.1f)) { LinearVelocity = new Vector3(100, 0, 0) });
        var box = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.1f)))
        {
            Position = new Vector3(0, 1, 0),
            LinearVelocity = new Vector3(80, 0, 0),
        });
        Run(world, 1);
        Assert.True(world.Get(bullet).Center.X < 4.95f, $"sphere at {world.Get(bullet).Center.X} went through the wall");
        Assert.True(world.Get(box).Center.X < 4.95f, $"box at {world.Get(box).Center.X} went through the wall");

        var gravity = new PhysicsWorld();
        Ground(gravity);
        var bouncy = gravity.CreateBody(new BodyDesc(new SphereShape(0.25f))
        {
            Position = new Vector3(0, 2.25f, 0),
            Material = PhysicsMaterial.Default with { Restitution = 1 },
        });
        var dead = gravity.CreateBody(new BodyDesc(new SphereShape(0.25f)) { Position = new Vector3(3, 2.25f, 0) });
        f32 bouncyApex = 0, deadApex = 0;
        var landed = false;
        for (var i = 0; i < 240; i++)
        {
            gravity.Step(Dt);
            var y = gravity.Get(bouncy).Origin.Y;
            landed |= y < 0.4f;
            if (landed) bouncyApex = MathF.Max(bouncyApex, y);
            if (i > 60) deadApex = MathF.Max(deadApex, gravity.Get(dead).Origin.Y);
        }

        Assert.True(bouncyApex > 1.8f, $"restitution 1 bounced to {bouncyApex} of 2.25");
        Assert.True(deadApex < 0.35f, $"restitution 0 bounced to {deadApex}");

        // A box landing flat at 40 m/s (a fall from 80 m) bounces straight up: solving its four corners one after
        // another once made it come off spinning and sliding.
        var flat = new PhysicsWorld();
        Ground(flat);
        var crate = flat.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f)))
        {
            Position = new Vector3(0, 1.2f, 0), LinearVelocity = new Vector3(0, -40, 0),
            Material = new PhysicsMaterial(Friction: 0.5f, Restitution: 0.1f, Density: 600),
        });
        for (var i = 0; i < 3; i++) flat.Step(1 / 50f);
        Assert.True(flat.Get(crate).AngularVelocity.Length() < 0.05f, $"spins at {flat.Get(crate).AngularVelocity}");
        Run(flat, 2);
        var rest = flat.Get(crate).Center;
        Assert.True(new Vector2(rest.X, rest.Z).Length() < 0.05f, $"slid to {rest}");
    }

    [Fact]
    public void ImpactsSayWhoMetWhereAndHowFast()
    {
        var world = new PhysicsWorld();
        var ground = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(50, 1, 50)))
        {
            Type = BodyType.Static, Position = new Vector3(0, -1, 0), Material = SurfaceMaterials.Get(SurfaceMaterial.Stone),
        });
        var ball = world.CreateBody(new BodyDesc(new SphereShape(0.5f))
        {
            Position = new Vector3(3, 2.5f, 0), Material = SurfaceMaterials.Get(SurfaceMaterial.Metal),
        });
        List<Impact> impacts = [];
        for (var i = 0; i < 300; i++)
        {
            world.Step(Dt);
            foreach (var impact in world.Impacts) impacts.Add(impact);
        }

        // Once, after a fall of 2 m; lying there afterwards is none.
        var landing = Assert.Single(impacts);
        Assert.Equal(new HashSet<BodyId> { ground, ball }, [landing.A, landing.B]);
        AssertNear(new Vector3(3, 0, 0), landing.At, 0.15f, "where it landed");
        Assert.Equal(MathF.Sqrt(2 * 9.81f * 2), landing.Speed, 0.3f);
        Assert.Equal(SurfaceMaterial.Metal, world.Get(ball).Material.Surface);
    }

    [Fact]
    public void FrictionHoldsOnASlopeAndIceSlides()
    {
        var world = new PhysicsWorld();
        var slope = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.35f); // 20°, needs friction above tan(20°) = 0.36
        world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(10, 0.5f, 10))) { Type = BodyType.Static, Rotation = slope });
        var up = Vector3.Transform(Vector3.UnitY, slope);
        var grippy = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = up * 1.0f, Rotation = slope });
        var ice = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f)))
        {
            Position = up * 1.0f + Vector3.Transform(new Vector3(0, 0, 3), slope),
            Rotation = slope,
            Material = PhysicsMaterial.Default with { Friction = 0 },
        });
        var grippyStart = world.Get(grippy).Origin;
        var iceStart = world.Get(ice).Origin;

        Run(world, 2);

        Assert.True(Vector3.Distance(grippyStart, world.Get(grippy).Origin) < 0.05f,
            $"friction 0.6 slid {Vector3.Distance(grippyStart, world.Get(grippy).Origin)} m");
        Assert.True(Vector3.Distance(iceStart, world.Get(ice).Origin) > 2, "frictionless box slid");
    }

    [Fact]
    public void FreeSpinKeepsItsSpeedAndKinematicBodiesPush()
    {
        var world = new PhysicsWorld(new PhysicsSettings { Gravity = Vector3.Zero });
        var spinner = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f, 1, 0.5f)))
        {
            Position = new Vector3(0, 10, 0),
            AngularVelocity = new Vector3(0, 3, 0),
        });
        Run(world, 10);
        AssertNear(new Vector3(0, 3, 0), world.Get(spinner).AngularVelocity, 0.01f, "spin without drag");
        AssertNear(new Vector3(0, 10, 0), world.Get(spinner).Origin, 1e-3f, "spinner stays in place");
        Assert.True(world.Get(spinner).IsAwake);

        var pushing = new PhysicsWorld();
        Ground(pushing);
        var crate = pushing.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = new Vector3(2, 0.5f, 0) });
        Run(pushing, 1); // let it settle and sleep
        var pusher = pushing.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f, 0.5f, 1)))
        {
            Type = BodyType.Kinematic,
            Position = new Vector3(0, 0.6f, 0),
            LinearVelocity = new Vector3(1, 0, 0),
        });
        Run(pushing, 3);
        Assert.Equal(3, pushing.Get(pusher).Origin.X, 0.01f); // not slowed by the crate
        Assert.True(pushing.Get(crate).Origin.X > 3.5f, $"crate pushed to {pushing.Get(crate).Origin.X}");
    }

    [Fact]
    public void RemovingSupportWakesSleepersAndIdsGoStale()
    {
        var world = new PhysicsWorld();
        var floor = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(2, 0.5f, 2))) { Type = BodyType.Static });
        world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(50, 0.5f, 50))) { Type = BodyType.Static, Position = new Vector3(0, -5, 0) });
        var crate = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = new Vector3(0, 1, 0), StartAsleep = true });
        Assert.False(world.Get(crate).IsAwake);

        world.DestroyBody(floor);
        Assert.False(world.IsValid(floor));
        Assert.Throws<ArgumentException>(() => world.Get(floor));
        Run(world, 2);
        Assert.Equal(-4, world.Get(crate).Origin.Y, 0.03f);

        // The freed slot is reused with a new generation; the old id stays invalid.
        var reused = world.CreateBody(new BodyDesc(new SphereShape(1)) { Type = BodyType.Static, Position = new Vector3(10, 0, 0) });
        Assert.Equal(floor.Index, reused.Index);
        Assert.NotEqual(floor.Generation, reused.Generation);
        Assert.False(world.IsValid(floor));
    }

    [Fact]
    public void TriangleMeshesHoldBodiesFromEitherSideAndDontCatchOnSeams()
    {
        var world = new PhysicsWorld();
        Assert.Throws<ArgumentException>(() => world.CreateBody(new BodyDesc(Grid(2, 1, clockwise: false))));

        // A floor of 1 m cells, 800 triangles: a frictionless box slides across 12 seams and their diagonals.
        world.CreateBody(new BodyDesc(Grid(20, 20, clockwise: false)) { Type = BodyType.Static });
        var slider = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f)))
        {
            Position = new Vector3(-7, 0.5f, 0.3f),
            LinearVelocity = new Vector3(6, 0, 0),
            Material = PhysicsMaterial.Default with { Friction = 0 },
        });
        var sphere = world.CreateBody(new BodyDesc(new SphereShape(0.5f)) { Position = new Vector3(0, 1, 5) });
        var capsule = world.CreateBody(new BodyDesc(new CapsuleShape(0.5f, 0.25f))
        {
            Position = new Vector3(0, 1, -5),
            Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2),
        });

        // Wound the other way: the side a body comes from decides, not the winding. One box arrives at 40 m/s.
        world.CreateBody(new BodyDesc(Grid(8, 2, clockwise: true)) { Type = BodyType.Static, Position = new Vector3(40, 0, 0) });
        var dropped = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = new Vector3(39, 2, 0) });
        var fast = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f)))
        {
            Position = new Vector3(41.5f, 1.5f, 0),
            LinearVelocity = new Vector3(0, -40, 0),
        });

        // A tilted mesh body: its transform applies. 20° needs friction above 0.36.
        var slope = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.35f);
        var up = Vector3.Transform(Vector3.UnitY, slope);
        var rampAt = new Vector3(80, 0, 0);
        world.CreateBody(new BodyDesc(Grid(20, 4, clockwise: false)) { Type = BodyType.Static, Position = rampAt, Rotation = slope });
        var grippy = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f))) { Position = rampAt + up * 0.5f, Rotation = slope });
        var ice = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f)))
        {
            Position = rampAt + up * 0.5f + new Vector3(0, 0, 3),
            Rotation = slope,
            Material = PhysicsMaterial.Default with { Friction = 0 },
        });
        var grippyStart = world.Get(grippy).Origin;
        var iceStart = world.Get(ice).Origin;

        f32 sliderBounce = 0, sliderSpin = 0;
        for (var i = 0; i < 120; i++)
        {
            world.Step(Dt);
            if (i < 5) continue; // settling onto the floor
            sliderBounce = MathF.Max(sliderBounce, MathF.Abs(world.Get(slider).LinearVelocity.Y));
            sliderSpin = MathF.Max(sliderSpin, world.Get(slider).AngularVelocity.Length());
        }

        var slid = world.Get(slider);
        Assert.True(sliderBounce < 0.1f && sliderSpin < 0.1f, $"slider caught on a seam: bounce {sliderBounce} m/s, spin {sliderSpin} rad/s");
        Assert.True(slid.LinearVelocity.X > 5.9f, $"slider slowed to {slid.LinearVelocity.X} m/s");
        AssertNear(new Vector3(5, 0.5f, 0.3f), slid.Origin, 0.05f, "slider");
        Assert.Equal(0.5f, world.Get(sphere).Origin.Y, 0.02f);
        Assert.Equal(0.25f, world.Get(capsule).Origin.Y, 0.02f);
        Assert.Equal(0.5f, world.Get(dropped).Origin.Y, 0.02f);
        Assert.Equal(0.5f, world.Get(fast).Origin.Y, 0.05f);
        Assert.True(Vector3.Distance(grippyStart, world.Get(grippy).Origin) < 0.05f,
            $"friction 0.6 slid {Vector3.Distance(grippyStart, world.Get(grippy).Origin)} m on the ramp");
        Assert.True(Vector3.Distance(iceStart, world.Get(ice).Origin) > 2, "frictionless box didn't slide down the ramp");
    }

    [Fact]
    public void CompoundBodiesWeighTheirPartsAndRestOnTheGroundMeshesAndEachOther()
    {
        // An L: a 2 m beam with a post on one end. Its mass is the parts' (density 1000).
        var shape = new CompoundShape([
            new CompoundChild(ConvexHull.Box(new Vector3(1, 0.25f, 0.25f)), RigidTransform.Identity),
            new CompoundChild(ConvexHull.Box(new Vector3(0.25f, 0.5f, 0.25f)), new RigidTransform(new Vector3(0.75f, 0.75f, 0), Quaternion.Identity)),
        ]);
        Assert.Equal(1000 * (2 * 0.5f * 0.5f + 0.5f * 1 * 0.5f), shape.ComputeMass(1000).Mass, 0.5f);

        var world = new PhysicsWorld();
        Ground(world);
        world.CreateBody(new BodyDesc(Grid(8, 4, clockwise: false)) { Type = BodyType.Static, Position = new Vector3(20, 2, 0) });
        var tumbling = world.CreateBody(new BodyDesc(shape)
        {
            Position = new Vector3(0, 3, 0),
            Rotation = Quaternion.CreateFromYawPitchRoll(0.3f, 0.2f, 0.4f),
        });
        var onMesh = world.CreateBody(new BodyDesc(shape) { Position = new Vector3(20, 4, 0) });
        // A piece far from its body's origin, as a roof block keeps the house's base: the origin starts under the mesh
        // floor while the piece is above it. Which side it is on goes by the piece, so it rests on the floor.
        var far = world.CreateBody(new BodyDesc(new CompoundShape([
            new CompoundChild(ConvexHull.Box(new Vector3(0.5f, 0.25f, 0.5f))
                .Transformed(new RigidTransform(new Vector3(0, 3, 0), Quaternion.Identity)), RigidTransform.Identity),
        ])) { Position = new Vector3(22.5f, -0.7f, 2.5f) });
        var below = world.CreateBody(new BodyDesc(shape) { Position = new Vector3(-6, 0.25f, 0) });
        var stacked = world.CreateBody(new BodyDesc(shape) { Position = new Vector3(-6, 1.5f, 0) });

        Run(world, 4);

        Assert.Equal(0, world.AwakeCount);
        Assert.Equal(0, Lowest(tumbling), 0.03f); // came down on some side of the L, not into the ground
        Assert.Equal(2, Lowest(onMesh), 0.03f);
        Assert.Equal(2, Lowest(far), 0.03f);
        Assert.Equal(0, Lowest(below), 0.03f);
        Assert.True(Lowest(stacked) > 0.45f, $"the upper L sank to {Lowest(stacked)}");

        // Rays find the top of the stack, the mesh floor beside the L on it, and nothing in the sky.
        var down = -Vector3.UnitY;
        var top = world.RayCast(new Vector3(-6.5f, 20, 0), down, 50)!.Value;
        Assert.Equal(stacked, top.Body);
        Assert.True(top.Normal.Y > 0.5f, $"the normal {top.Normal} faces away from the ray");
        var floor = world.RayCast(new Vector3(17, 20, 3), down, 50)!.Value;
        Assert.Equal(18, floor.Distance, 1e-3f);
        Assert.Null(world.RayCast(new Vector3(0, 20, 0), Vector3.UnitY, 50));

        f32 Lowest(BodyId id)
        {
            ref readonly var body = ref world.Get(id);
            return body.Shape.ComputeBounds(new RigidTransform(body.Origin, body.Rotation)).Min.Y;
        }
    }

    /// <summary>A square floor of <paramref name="cells"/>² cells at y = 0, two triangles each.</summary>
    internal static TriangleMeshShape Grid(f32 size, i32 cells, bool clockwise)
    {
        var vertices = new List<Vector3>();
        var indices = new List<u32>();
        for (var z = 0; z <= cells; z++)
        for (var x = 0; x <= cells; x++)
            vertices.Add(new Vector3((x / (f32)cells - 0.5f) * size, 0, (z / (f32)cells - 0.5f) * size));
        for (var z = 0; z < cells; z++)
        for (var x = 0; x < cells; x++)
        {
            var a = (u32)(z * (cells + 1) + x);
            var b = a + 1;
            var c = a + (u32)cells + 1;
            var d = c + 1;
            // Counter-clockwise seen from above (+Y) is a, c, b with X right and Z towards the viewer.
            if (clockwise) indices.AddRange([a, b, c, b, d, c]);
            else indices.AddRange([a, c, b, b, c, d]);
        }

        return new TriangleMeshShape(vertices.ToArray(), indices.ToArray());
    }

    internal static BodyId Ground(PhysicsWorld world) =>
        world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(50, 1, 50))) { Type = BodyType.Static, Position = new Vector3(0, -1, 0) });

    internal static void Run(PhysicsWorld world, f32 seconds)
    {
        for (var i = 0; i < (i32)MathF.Round(seconds / Dt); i++) world.Step(Dt);
    }
}

/// <summary>
/// Bigger scenes for debugging and timing. Explicit, so a plain test run skips them; run with
/// <c>dotnet test --project Tests/Common/Common.csproj -- --filter-class "*PhysicsSceneTests" --explicit on</c>.
/// </summary>
public sealed class PhysicsSceneTests
{
    [Fact(Explicit = true)]
    public void PyramidStandsAndBoxesOverAGapInItsBaseFall()
    {
        var world = new PhysicsWorld();
        PhysicsWorldTests.Ground(world);
        const i32 rows = 15;
        var bodies = new List<BodyId>();
        var baseMiddle = new List<BodyId>();
        var overGap = new List<BodyId>();
        for (var row = 0; row < rows; row++)
        for (var i = 0; i < rows - row; i++)
        {
            var id = world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f)))
            {
                Position = new Vector3(i - (rows - row - 1) * 0.5f, 0.5f + row, 0),
            });
            bodies.Add(id);
            if (row == 0 && Math.Abs(i - rows / 2) <= 1) baseMiddle.Add(id);
            if (row == 1 && i is rows / 2 - 1 or rows / 2) overGap.Add(id);
        }

        PhysicsWorldTests.Run(world, 6);
        var output = TestContext.Current.TestOutputHelper!;
        var top = world.Get(bodies[^1]).Origin;
        output.WriteLine($"Pyramid of {bodies.Count} after 6 s: top at {top}, awake {world.AwakeCount}");
        AssertNear(new Vector3(0, rows - 0.5f, 0), top, 0.1f, "pyramid top");
        Assert.Equal(0, world.AwakeCount);

        // One missing box is bridged (each box above still rests half on a neighbour). With three gone the two boxes
        // over the gap fall; the rows above overhang by half a box each and stand as a corbelled arch.
        foreach (var id in baseMiddle)
        {
            world.DestroyBody(id);
            bodies.Remove(id);
        }

        PhysicsWorldTests.Run(world, 4);
        top = world.Get(bodies[^1]).Origin;
        output.WriteLine($"After removing three base boxes: top at {top}, awake {world.AwakeCount}");
        foreach (var id in overGap)
            Assert.True(world.Get(id).Origin.Y < 0.6f, $"a box over the gap stayed up at {world.Get(id).Origin}");
    }

    [Fact(Explicit = true)]
    public void TimingOfAThousandBoxesFallingIntoAPile()
    {
        var output = TestContext.Current.TestOutputHelper!;
        var world = new PhysicsWorld();
        PhysicsWorldTests.Ground(world);
        var random = new Random(7);
        for (var i = 0; i < 1000; i++)
            world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(0.5f)))
            {
                Position = new Vector3(random.NextSingle() * 10 - 5, 1 + i * 0.3f, random.NextSingle() * 10 - 5),
                Rotation = Quaternion.CreateFromYawPitchRoll(random.NextSingle() * 6, random.NextSingle() * 6, 0),
            });

        var watch = new Stopwatch();
        var worst = TimeSpan.Zero;
        for (var step = 0; step < 900; step++)
        {
            var before = watch.Elapsed;
            watch.Start();
            world.Step(PhysicsWorldTests.Dt);
            watch.Stop();
            if (watch.Elapsed - before > worst) worst = watch.Elapsed - before;
            if (step % 150 == 149)
                output.WriteLine($"step {step + 1}: awake {world.AwakeCount}, contacts {world.ContactCount}, " +
                                 $"mean {watch.Elapsed.TotalMilliseconds / (step + 1):F2} ms, worst {worst.TotalMilliseconds:F2} ms");
        }
    }
}
