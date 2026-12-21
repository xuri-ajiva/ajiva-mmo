using System.Numerics;
using Common.Physics;
using Xunit;

namespace Server.Tests.Scenes;

/// <summary>
/// The first destruction scene (P13.1, physics only): a house of wall blocks with a roof, standing on its bottom row. A
/// laser beam bores through the front and back walls, then a tilted plane slices the house, and what is above the cut
/// slides off as one body. Renders each stage; for looking, not for every test run.
/// </summary>
public sealed class HouseCutScene(ITestOutputHelper output)
{
    private const f32 Dt = 0.02f;

    /// <summary>Plaster on plaster: slides on a slope steeper than about 17°.</summary>
    private static readonly PhysicsMaterial Plaster = new(Friction: 0.3f, Restitution: 0, Density: 1800);

    [Fact(Explicit = true)]
    public void House_bored_then_sliced()
    {
        var world = new PhysicsWorld();
        world.CreateBody(new BodyDesc(ConvexHull.Box(new Vector3(20, 1, 20)))
        {
            Type = BodyType.Static, Position = new Vector3(0, -1, 0), Material = Plaster,
        });
        var house = new StructureBody(world, new Structure(House()), RigidTransform.Identity, Plaster);
        var pieces = house.Structure.Count;
        var folder = Path.Combine(AppContext.BaseDirectory, "scenes", nameof(House_bored_then_sliced));
        Directory.CreateDirectory(folder);
        Render(Path.Combine(folder, "0-standing.png"), house, world);

        // A beam 0.5 m in radius along z at 1.5 m: through the front wall and out the back.
        var beam = HullCutter.Cylinder(0.5f, 10, sides: 16);
        var bored = house.Cut(beam, new RigidTransform(new Vector3(0, 1.5f, 0),
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2)));
        output.WriteLine($"bored: {bored.Removed.Count} pieces cut into {bored.Added.Count}, {bored.Debris.Count} debris, " +
                         $"{bored.Loose.Count} loose; {pieces} pieces before, {house.Structure.Count} now");
        Assert.Equal(2 * 2, bored.Removed.Count); // two blocks in each wall: the beam is 1 m wide, centred on a joint
        Assert.Empty(bored.Loose);
        Run(world, 0.5f);
        Render(Path.Combine(folder, "1-bored.png"), house, world);

        // A plane rising 24° towards -x: 1 m up at the right wall, through the roof towards the left one. What is above
        // slides to the right, over the end of the right wall, and drops.
        var normal = Vector3.Normalize(new Vector3(0.45f, 1, 0));
        var sliced = house.Slice(CutPlane.Through(new Vector3(0, 2.4f, 0), normal));
        output.WriteLine($"sliced: {sliced.Removed.Count} pieces cut into {sliced.Added.Count}, {sliced.Debris.Count} " +
                         $"debris, {sliced.Loose.Count} loose groups of {string.Join(", ", sliced.Loose.Select(g => g.Length))}");
        var top = Assert.Single(house.Loose);
        var start = world.Get(top.Body).Center;
        Render(Path.Combine(folder, "2-sliced.png"), house, world);

        Run(world, 1);
        Render(Path.Combine(folder, "3-sliding.png"), house, world);
        Run(world, 3);
        Render(Path.Combine(folder, "4-down.png"), house, world);

        var moved = world.Get(top.Body).Center - start;
        output.WriteLine($"the top moved {moved:F2} and is {(world.Get(top.Body).IsAwake ? "awake" : "asleep")}; images: {folder}");
        Assert.True(moved.X > 1, $"the top only moved {moved.X:F2} m down the slope");
        foreach (var piece in top.Pieces)
        {
            var body = world.Get(top.Body);
            Assert.True(piece.ComputeBounds(new RigidTransform(body.Origin, body.Rotation)).Min.Y > -0.05f, "a piece sank into the ground");
        }
    }

    /// <summary>6 by 6 m, walls 0.3 m thick and 3 m high in rows of 1 m blocks, a roof of four slabs; the bottom row is anchored.</summary>
    private static IEnumerable<StructurePiece> House()
    {
        const f32 half = 3, wall = 0.3f;
        for (var row = 0; row < 3; row++)
        {
            var y = row + 0.5f;
            var anchored = row == 0;
            for (var x = 0; x < 6; x++)
            {
                yield return Block(new Vector3(-half + x + 0.5f, y, -half + wall / 2), new Vector3(0.5f, 0.5f, wall / 2), anchored);
                yield return Block(new Vector3(-half + x + 0.5f, y, half - wall / 2), new Vector3(0.5f, 0.5f, wall / 2), anchored);
            }

            const f32 inner = 2 * (half - wall);
            for (var z = 0; z < 5; z++)
            {
                var length = inner / 5;
                var center = -half + wall + (z + 0.5f) * length;
                yield return Block(new Vector3(-half + wall / 2, y, center), new Vector3(wall / 2, 0.5f, length / 2), anchored);
                yield return Block(new Vector3(half - wall / 2, y, center), new Vector3(wall / 2, 0.5f, length / 2), anchored);
            }
        }

        for (var i = 0; i < 4; i++)
            yield return Block(new Vector3(i % 2 == 0 ? -1.5f : 1.5f, 3.15f, i < 2 ? -1.5f : 1.5f), new Vector3(1.5f, 0.15f, 1.5f), false);
    }

    private static StructurePiece Block(Vector3 center, Vector3 halfExtents, bool anchored) =>
        new(ConvexHull.Box(halfExtents).Transformed(new RigidTransform(center, Quaternion.Identity)), anchored);

    private static void Run(PhysicsWorld world, f32 seconds)
    {
        for (var i = 0; i < (i32)MathF.Round(seconds / Dt); i++) world.Step(Dt);
    }

    /// <summary>Left: from the front at an angle; right: from the side. Standing pieces grey, loose ones orange.</summary>
    private static void Render(string path, StructureBody house, PhysicsWorld world)
    {
        const i32 panel = 600;
        var image = new SceneImage(panel * 2, panel);
        Vector3[] views = [new(-0.5f, -0.45f, 0.75f), new(0, -0.2f, 1)];
        for (var v = 0; v < views.Length; v++)
        {
            image.Panel(v * panel, 0, panel, panel, new Vector3(1, 1.5f, 0), views[v], Vector3.UnitY, 7, SceneImage.Rgb(30, 30, 36));
            image.Quad(new Vector3(-12, 0, -12), new Vector3(-12, 0, 12), new Vector3(12, 0, 12), new Vector3(12, 0, -12),
                SceneImage.Rgb(70, 72, 70));
            foreach (var piece in house.Structure.Pieces)
                if (piece is not null) image.Hull(piece.Hull, house.Transform, SceneImage.Rgb(190, 190, 185));
            foreach (var loose in house.Loose)
            {
                var body = world.Get(loose.Body);
                var placed = new RigidTransform(body.Origin, body.Rotation);
                foreach (var piece in loose.Pieces) image.Hull(piece, placed, SceneImage.Rgb(225, 140, 70));
            }
        }

        image.Save(path);
    }
}
