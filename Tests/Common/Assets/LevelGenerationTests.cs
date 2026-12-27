using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Assets.Generation;
using Engine.Common.Core.Ecs;
using MemoryPack;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class LevelGenerationTests
{
    private static readonly AssetId Block = AssetId.FromKey("block"), Tree = AssetId.FromKey("tree"), Stone = AssetId.FromKey("stone");

    private static GeneratorPart Cube(AssetId mesh, AssetId material = default, Vector3 at = default, bool isBody = true) =>
        new(mesh, material, Matrix4x4.CreateTranslation(at), new Vector3(-0.5f), new Vector3(0.5f), ShadowCasting.On, isBody);

    private static GeneratorData Data(string generator, params (string Field, f32 Number, AssetId[] Assets)[] values) => new(generator,
        [.. values.Select(value => new GeneratorValue(value.Field, value.Number, value.Assets))],
        [
            new GeneratorShape(Block, [Cube(Block)]),
            new GeneratorShape(Tree, [Cube(Block, Stone, new Vector3(0, 0.5f, 0)), Cube(Tree, Stone, new Vector3(0, 3, 0), isBody: false)]),
        ]);

    private static GeneratorData Sample(string generator) => generator switch
    {
        "forest" => Data("forest", ("trees", 0, [Tree]), ("plants", 0, [Tree]), ("rocks", 0, [Block]), ("rockMaterial", 0, [Stone])),
        "rooms" => Data("rooms", ("block", 0, [Block]), ("wallMaterial", 0, [Stone]), ("floorMaterial", 0, [Stone]), ("corridorMaterial", 0, [Stone]),
            ("pillar", 0, [Block]), ("lampMaterial", 0, [Stone]), ("fire", 0, [Tree]), ("clutter", 0, [Tree])),
        "floor" => Data("floor", ("block", 0, [Block]), ("material", 0, [Stone]), ("postMaterial", 0, [Stone])),
        "roadside" => Data("roadside", ("trees", 0, [Tree]), ("hillTrees", 0, [Tree]), ("bushes", 0, [Tree]), ("grass", 0, [Tree]), ("bankGrass", 0, [Tree]),
            ("leaves", 0, [Tree]), ("post", 0, [Tree]), ("fencePost", 0, [Tree]), ("probes", 3, [])),
        _ => throw new ArgumentOutOfRangeException(nameof(generator), generator, null),
    };

    [Fact]
    public void Random_numbers_are_those_of_SplitMix64()
    {
        var random = new GeneratorRandom(1234567);
        Assert.Equal<u64[]>([6457827717110365317, 3203168211198807973, 9817491932198370423], [random.Next(), random.Next(), random.Next()]);
        Assert.All(Enumerable.Range(0, 1000), _ => Assert.InRange(random.Between(-2, 3), -2, 3));
        Assert.Equal(new GeneratorRandom(5).Fork(1).Next(), new GeneratorRandom(5).Fork(1).Next());
        Assert.NotEqual(new GeneratorRandom(5).Fork(1).Next(), new GeneratorRandom(5).Fork(2).Next());
    }

    [Fact]
    public void Sine_and_cosine_are_right_for_every_angle()
    {
        for (var degrees = -720f; degrees <= 720; degrees += 0.7f)
        {
            var (sin, cos) = GeneratorMath.SinCos(degrees);
            Assert.InRange(sin - Math.Sin(degrees * Math.PI / 180), -1e-7, 1e-7);
            Assert.InRange(cos - Math.Cos(degrees * Math.PI / 180), -1e-7, 1e-7);
        }

        Assert.Equal((1, 0), GeneratorMath.SinCos(90));
    }

    /// <summary>
    /// Clients and servers on other platforms must get the same, so this fails there if one of them doesn't. When a
    /// generator is changed on purpose, take the new one.
    /// </summary>
    [Theory]
    [InlineData("forest", "2b50c259d796")]
    [InlineData("rooms", "4807fd08200b")]
    [InlineData("floor", "69993cd627e0")]
    [InlineData("roadside", "bf0781fcf2fc")]
    public void A_seed_makes_the_same_level_everywhere(string generator, string fingerprint) =>
        Assert.Equal(fingerprint, GeneratedLevel.Of(Sample(generator), 7).Fingerprint());

    [Theory]
    [InlineData("forest")]
    [InlineData("rooms")]
    [InlineData("floor")]
    [InlineData("roadside")]
    public void Everything_is_inside_the_bounds_whatever_the_seed(string generator)
    {
        var data = Sample(generator);
        var (min, max) = LevelGenerators.Get(generator).Bounds(new GeneratorInput(data));
        for (var seed = 0ul; seed < 20; seed++)
        {
            var level = GeneratedLevel.Of(data, seed);
            Assert.NotEqual(0, level.PieceCount);
            foreach (var collider in level.Collision().Instances)
                Assert.True(Vector3.Min(min - new Vector3(0.01f), collider.BoundsMin) == min - new Vector3(0.01f) &&
                            Vector3.Max(max + new Vector3(0.01f), collider.BoundsMax) == max + new Vector3(0.01f),
                    $"seed {seed}: {collider.BoundsMin} to {collider.BoundsMax} is not in {min} to {max}");
        }
    }

    [Fact]
    public void A_place_beside_a_road_is_found_again()
    {
        var road = new RoadShape();
        for (var along = -20f; along < 140; along += 3.7f)
        {
            foreach (var right in (ReadOnlySpan<f32>)[-9, -2.3f, 0, 3.4f, 12])
            {
                var found = road.Nearest(road.At(along, right));
                Assert.InRange(found.Right - right, -0.05f, 0.05f);
                Assert.InRange(found.Along - along, -0.5f, 0.5f);
            }
        }
    }

    [Fact]
    public void Nothing_but_leaves_lies_on_the_road()
    {
        var road = new RoadShape();
        var level = GeneratedLevel.Of(Data("roadside", ("trees", 0, [Tree]), ("bushes", 0, [Tree]), ("grass", 0, [Tree]), ("bankGrass", 0, [Tree]),
            ("post", 0, [Tree]), ("fencePost", 0, [Tree])), 3);
        foreach (var piece in level.Render().Geometry.Instances)
        {
            var (_, right) = road.Nearest(new Vector2(piece.Transform.M41, piece.Transform.M43));
            Assert.True(right < -road.Width / 2 || right > road.Width / 2, $"Something is {right} m from the middle.");
        }
    }

    [Fact]
    public void Only_the_trunks_of_trees_collide()
    {
        var level = GeneratedLevel.Of(Data("forest", ("trees", 0, [Tree])), 1);
        Assert.Equal(level.PieceCount * 2, level.Render().Geometry.Instances.Count);
        Assert.Equal(level.PieceCount, level.Collision().Instances.Count);
        Assert.All(level.Collision().Instances, collider => Assert.Equal(Block, collider.Mesh));
    }

    [Fact]
    public void Every_room_can_be_reached_from_the_entrance()
    {
        const f32 cell = 0.25f;
        for (var seed = 0ul; seed < 20; seed++)
        {
            var level = GeneratedLevel.Of(Data("rooms", ("block", 0, [Block]), ("wallMaterial", 0, [Stone]), ("floorMaterial", 0, [Stone]),
                ("corridorMaterial", 0, [Stone])), seed);
            HashSet<(i32, i32)> free = [];
            foreach (var floor in level.Collision().Instances.Where(piece => MathF.Abs(piece.BoundsMax.Y) < 0.001f))
                Fill(floor, inside => free.Add(inside));
            foreach (var wall in level.Collision().Instances.Where(piece => piece.BoundsMin.Y < 1 && piece.BoundsMax.Y > 1))
                Fill(wall, inside => free.Remove(inside));

            var start = Assert.Single(level.Markers).Position;
            Stack<(i32 X, i32 Z)> next = new([((i32)MathF.Floor(start.X / cell), (i32)MathF.Floor(start.Z / cell))]);
            Assert.Contains(next.Peek(), free);
            while (next.TryPop(out var at))
            {
                if (!free.Remove(at)) continue;
                next.Push((at.X + 1, at.Z));
                next.Push((at.X - 1, at.Z));
                next.Push((at.X, at.Z + 1));
                next.Push((at.X, at.Z - 1));
            }

            Assert.Empty(free);
        }

        void Fill(LevelColliderInstance piece, Action<(i32, i32)> visit)
        {
            for (var x = (i32)MathF.Floor(piece.BoundsMin.X / cell); (x + 0.5f) * cell < piece.BoundsMax.X; x++)
                for (var z = (i32)MathF.Floor(piece.BoundsMin.Z / cell); (z + 0.5f) * cell < piece.BoundsMax.Z; z++)
                    if ((x + 0.5f) * cell > piece.BoundsMin.X && (z + 0.5f) * cell > piece.BoundsMin.Z) visit((x, z));
        }
    }

    private const string World = """
        {
          "nodes": [
            {
              "name": "Woods", "position": [100, 0, 0],
              "sublevel": {
                "generator": "forest", "generate": "GENERATE", SEED
                "parameters": { "radius": 20, "trees": ["../Props/pine.prefab.json"], "rocks": "../Props/block.obj#mesh/Block", "rockMaterial": "../Props/box.obj#material/Red" }
              }
            }
          ]
        }
        """;

    private static (LevelCookerTests.ProjectKit Kit, MemoryBlobStore Store, AssetCatalog Catalog, LevelSubLevel Woods) Cook(string generate, string seed)
    {
        var kit = new LevelCookerTests.ProjectKit();
        File.WriteAllText(Path.Combine(kit.PropsDir, "pine.prefab.json"), """
            {
              "entities": [
                { "components": { "RigidBody": { "Type": "Static" }, "Renderable": { "Mesh": "block.obj#mesh/Block", "Material": "box.obj#material/Red" } } },
                { "parent": 0, "components": { "Position": { "Value": [0, 2, 0] }, "Renderable": { "Mesh": "block.obj#mesh/Block", "Material": "box.obj#material/Red" } } }
              ]
            }
            """);
        var store = new MemoryBlobStore();
        var (session, id) = kit.CookLevel("world.level.json", World.Replace("GENERATE", generate).Replace("SEED", seed), store: store);
        var catalog = session.BuildCatalog(null);
        Assert.True(catalog.TryGet(id, out var world));
        var render = MemoryPackSerializer.Deserialize<LevelRenderData>(BlobContent.Read(store, world.Blobs.First(blob => blob.Channel == AssetChannels.Render)))!;
        return (kit, store, catalog, Assert.Single(render.SubLevels));
    }

    [Fact]
    public async Task What_is_generated_when_it_loads_is_what_the_cook_would_have_made()
    {
        var token = TestContext.Current.CancellationToken;
        var cooked = Cook("cook", "\"seed\": 5,");
        var loaded = Cook("load", "\"seed\": 5,");
        using var _ = cooked.Kit;
        using var __ = loaded.Kit;
        Assert.True(cooked.Catalog.TryGet(cooked.Woods.Level, out var level) && level.Type == AssetType.Level);
        Assert.True(loaded.Catalog.TryGet(loaded.Woods.Level, out var generator) && generator.Type == AssetType.Generator);
        Assert.Equal((cooked.Woods.BoundsMin, cooked.Woods.BoundsMax), (loaded.Woods.BoundsMin, loaded.Woods.BoundsMax));

        var root = WorldRoot.Of("world", 1);
        var before = await LevelColliders.LoadAsync(new CookedSource(cooked.Store, cooked.Catalog), root, token: token);
        var after = await LevelColliders.LoadAsync(new CookedSource(loaded.Store, loaded.Catalog), root, token: token);
        Assert.Empty(after.Problems);
        Assert.NotEmpty(before.Colliders);
        Assert.Equal(before.Colliders.Select(collider => (collider.Transform, collider.Mesh)), after.Colliders.Select(collider => (collider.Transform, collider.Mesh)));
        Assert.Single(after.Generated);
        Assert.Empty(before.Generated);
    }

    [Fact]
    public async Task Without_a_seed_each_world_gets_its_own()
    {
        var token = TestContext.Current.CancellationToken;
        var (kit, store, catalog, woods) = Cook("load", "");
        using var _ = kit;
        Assert.True(woods.UsesWorldSeed);
        var source = new CookedSource(store, catalog);
        var one = await LevelColliders.LoadAsync(source, WorldRoot.Of("world", 1), token: token);
        var again = await LevelColliders.LoadAsync(source, WorldRoot.Of("world", 1), token: token);
        var other = await LevelColliders.LoadAsync(source, WorldRoot.Of("world", 2), token: token);
        Assert.Equal(one.Generated, again.Generated);
        Assert.NotEqual(one.Generated, other.Generated);
    }

    [Theory]
    [InlineData("\"generator\": \"crypt\"", "forest")]
    [InlineData("\"generator\": \"floor\", \"parameters\": { \"sise\": 5 }", "'sise'")]
    [InlineData("\"generator\": \"floor\", \"parameters\": { \"size\": 5 }", "from 64")]
    [InlineData("\"generator\": \"floor\", \"parameters\": { \"size\": 640 }", "'block'")]
    [InlineData("\"level\": \"town\", \"seed\": 5", "generator")]
    public void A_mistake_in_what_is_set_does_not_cook(string source, string named)
    {
        using var kit = new LevelCookerTests.ProjectKit();
        var problem = Assert.Throws<InvalidDataException>(() =>
            kit.CookLevel("world.level.json", $$"""{ "nodes": [ { "name": "Cave", "sublevel": { {{source}} } } ] }"""));
        Assert.Contains(named, problem.Message);
        Assert.Contains("Cave", problem.Message);
    }
}
