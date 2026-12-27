using System.Numerics;
using System.Text.Json.Nodes;
using Engine.Editor.Documents;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Xunit;

namespace Tests.Editor;

public sealed class LevelShadowSyncTests : IDisposable
{
    private const string Level = """
                                 {
                                   "assets": { "shapes": "../Props/shapes.obj", "crates": "../Props/crate-stack.prefab.json" },
                                   "environment": { "fog": { "enabled": true, "density": 0.03 } },
                                   "nodes": [
                                     {
                                       "name": "Hall", "position": [10, 0, 0], "rotation": [90, 0, 0],
                                       "children": [
                                         { "name": "Model", "position": [0, 0, 2], "model": "@shapes" },
                                         { "name": "Lamp", "position": [0, 3, 0], "light": { "radius": 16, "intensity": 9 } },
                                         { "name": "Mist", "zone": { "size": [4, 5, 6], "fog": { "density": 0.5 } } },
                                         { "name": "Wind", "trigger": { "size": [4, 5, 6], "wind": [1, 0, 0] } },
                                         { "name": "Crates", "position": [0, 0, 5], "prefab": "@crates" }
                                       ]
                                     },
                                     { "name": "Odd", "light": { "kind": "point" } },
                                     { "name": "Spawn", "marker": "player_spawn" }
                                   ]
                                 }
                                 """;

    private readonly PreviewKit _kit = new();
    private readonly LevelDocument _level = LevelDocument.Parse(Level, PreviewKit.LevelPath);
    private readonly LevelShadowSync _preview;

    public LevelShadowSyncTests() => _preview = new LevelShadowSync(_kit.World, _kit.Assets);

    public void Dispose() => _kit.Dispose();

    private LevelNode Hall => _level.Nodes[0];
    private LevelNode Child(string name) => Hall.Children.Single(node => node.Name == name);
    private Vector3 PositionOf(EntityId entity) => _kit.World.World.Position.Get(entity).Value;

    private async Task SyncWithModelAsync()
    {
        var version = _kit.Assets.Version;
        _preview.Sync(_level, _kit.Contains);
        await _kit.LoadedAsync(version);
        _preview.Sync(_level, _kit.Contains);
    }

    [Fact]
    public async Task Moving_a_node_moves_every_part_of_its_model_and_keeps_the_entities()
    {
        await SyncWithModelAsync();
        var parts = _preview.EntitiesOf(Child("Model").Id).ToArray();
        Assert.Equal(_kit.Shapes.Instances.Count, parts.Length);
        Assert.All(parts, part => Assert.Equal(Child("Model").Id, _preview.NodeOf(part)));
        // (0, 0, 2) in a room turned by 90 degrees and moved to x = 10.
        var expected = Vector3.Transform(_kit.Shapes.Instances[0].Transform.Translation,
            Matrix4x4.CreateTranslation(0, 0, 2) * Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(10, 0, 0));
        Assert.True(Vector3.Distance(expected, PositionOf(parts[0])) < 1e-4f, $"Got {PositionOf(parts[0])}");
        var before = parts.Select(PositionOf).ToArray();
        var renderables = _kit.World.World.Renderable.Revision;

        Hall.Position += Vector3.UnitY * 3;
        _preview.Sync(_level, _kit.Contains);

        Assert.Equal(parts, _preview.EntitiesOf(Child("Model").Id));
        Assert.All(parts.Zip(before), part =>
            Assert.True(Vector3.Distance(part.Second + Vector3.UnitY * 3, PositionOf(part.First)) < 1e-4f));
        Assert.Equal(renderables, _kit.World.World.Renderable.Revision);
    }

    [Fact]
    public async Task What_a_generator_makes_belongs_to_its_node()
    {
        var level = LevelDocument.Parse("""
            {
              "nodes": [ { "name": "Woods", "position": [50, 0, 0], "sublevel": { "generator": "forest", "seed": 3, "parameters": {
                "radius": 20, "rocks": "../Props/shapes.obj#mesh/Orb", "rockMaterial": "../Props/shapes.obj#material/Stone",
                "trees": ["../Props/crate-stack.prefab.json"] } } } ]
            }
            """, PreviewKit.LevelPath);
        for (var i = 0; i < 100 && _preview.Collision.Instances.Count == 0; i++)
        {
            _preview.Sync(level, _kit.Contains);
            await _kit.Assets.IdleAsync();
        }

        Assert.Null(_preview.ProblemOf(level.Nodes[0].Id));
        Assert.NotEmpty(_preview.Collision.Instances);
        var shown = _preview.EntitiesOf(level.Nodes[0].Id);
        Assert.NotEmpty(shown);
        Assert.All(shown, entity => Assert.InRange(PositionOf(entity).X, 29, 71));

        level.Nodes[0].SubLevel!["generator"] = "crypt";
        _preview.Sync(level, _kit.Contains);
        Assert.Contains("crypt", _preview.ProblemOf(level.Nodes[0].Id));
    }

    [Fact]
    public async Task A_generator_that_uses_something_not_cooked_is_a_problem_of_its_node()
    {
        var level = LevelDocument.Parse("""
            { "nodes": [ { "name": "Woods", "sublevel": { "generator": "forest", "parameters": { "trees": ["../Props/bush.prefab.json"] } } } ] }
            """, PreviewKit.LevelPath);
        for (var i = 0; i < 100 && _preview.ProblemOf(level.Nodes[0].Id) is null; i++)
        {
            _preview.Sync(level, _kit.Contains);
            await _kit.Assets.IdleAsync();
        }

        Assert.Contains("bush.prefab.json can't be shown until it is cooked", _preview.ProblemOf(level.Nodes[0].Id));
    }

    [Fact]
    public void Moving_a_node_moves_every_entity_of_a_prefab_below_it()
    {
        _preview.Sync(_level, _kit.Contains);
        var parts = _preview.EntitiesOf(Child("Crates").Id).ToArray();
        Assert.True(parts.Length > 1);
        var before = parts.Select(PositionOf).ToArray();

        Hall.Position += Vector3.UnitY * 3;
        _preview.Sync(_level, _kit.Contains);

        Assert.All(parts.Zip(before), part =>
            Assert.True(Vector3.Distance(part.Second + Vector3.UnitY * 3, PositionOf(part.First)) < 1e-4f));
    }

    [Fact]
    public void The_path_to_a_node_starts_at_the_outermost()
    {
        Assert.Equal([Hall.Id, Child("Lamp").Id], _level.PathTo(Child("Lamp").Id));
        Assert.Equal([Hall.Id], _level.PathTo(Hall.Id));
        Assert.Empty(_level.PathTo("gone"));

        var prefab = PrefabDocument.Parse("""{ "entities": [ {}, { "parent": 0 }, {}, { "parent": 1 } ] }""");
        Assert.Equal([prefab.Nodes[0].Id, prefab.Nodes[1].Id, prefab.Nodes[3].Id], prefab.PathTo(prefab.Nodes[3].Id));
        Assert.Empty(prefab.PathTo("gone"));
    }

    private const string Room = """
        {
          "physicsMaterials": { "floor": { "friction": 0.9 } },
          "environment": { "fog": { "density": 0.9 } },
          "nodes": [
            { "name": "Lamp", "position": [0, 0, 2], "light": { "radius": 4 } },
            { "name": "Table", "position": [1, 0, 0], "components": { "Health": { "Current": 1, "Max": 1 } }, "physics": { "material": "floor" } },
            { "name": "Spot", "marker": "spot" }
          ]
        }
        """;

    private (LevelDocument House, LevelNode[] Rooms) House(TemporaryFolder folder, string room, string settings)
    {
        File.WriteAllText(Path.Combine(folder.Path, "room.level.json"), room);
        var house = LevelDocument.Parse($$"""
            {
              "assets": { "room": "room.level.json" },
              "nodes": [
                { "name": "A", "position": [10, 0, 0], "sublevel": { "level": "@room"{{settings}} } },
                { "name": "B", "position": [20, 0, 0], "rotation": [90, 0, 0], "scale": [2, 2, 2], "sublevel": { "level": "room.level.json"{{settings}} } }
              ]
            }
            """, Path.Combine(folder.Path, "house.level.json"));
        return (house, [.. house.Nodes]);
    }

    [Fact]
    public void What_is_in_a_level_put_into_this_one_shows_at_its_node_and_belongs_to_it()
    {
        using var folder = new TemporaryFolder();
        var (house, rooms) = House(folder, Room, """, "embedded": true""");
        _preview.Sync(house, _kit.Contains);

        Assert.All(rooms, room => Assert.Null(_preview.ProblemOf(room.Id)));
        Assert.Equal(new Vector3(11, 0, 0), PositionOf(Assert.Single(_preview.EntitiesOf(rooms[0].Id))));
        Assert.True(Vector3.Distance(new Vector3(20, 0, -2), PositionOf(Assert.Single(_preview.EntitiesOf(rooms[1].Id)))) < 1e-4f);
        var lamps = _preview.Shapes.Where(shape => shape.Kind == PreviewShapeKind.Light).ToArray();
        Assert.Equal(rooms.Select(room => room.Id), lamps.Select(lamp => lamp.Node));
        Assert.True(Vector3.Distance(new Vector3(24, 0, 0), lamps[1].Transform.Position) < 1e-4f);
        // As in a cook: a level in another has no environment of its own.
        Assert.Null(_kit.World.Scene.CurrentLevelData!.Environment!.Fog);
        Assert.DoesNotContain(_preview.Shapes, shape => shape.Kind is PreviewShapeKind.Level or PreviewShapeKind.Place);
    }

    [Fact]
    public void A_changed_file_of_a_level_shows_on_the_next_sync()
    {
        using var folder = new TemporaryFolder();
        var (house, rooms) = House(folder, Room, "");
        _preview.Sync(house, _kit.Contains);
        Assert.Single(_preview.EntitiesOf(rooms[0].Id));
        var reach = _preview.Shapes.First(shape => shape.Kind == PreviewShapeKind.Level);
        Assert.Equal((new Vector3(10, 4, 0), new Vector3(16, 12, 16)), (reach.Transform.Position, reach.HalfExtents));

        var file = Path.Combine(folder.Path, "room.level.json");
        File.WriteAllText(file, """{ "nodes": [] }""");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        _preview.Sync(house, _kit.Contains);
        Assert.Empty(_preview.EntitiesOf(rooms[0].Id));
    }

    [Fact]
    public void A_level_that_contains_the_document_or_a_mistake_is_a_problem_of_its_node()
    {
        using var folder = new TemporaryFolder();
        var (house, rooms) = House(folder, """
            { "nodes": [ { "name": "Back", "sublevel": { "level": "house.level.json", "embedded": true } } ] }
            """, """, "embedded": true""");
        house.Save();
        _preview.Sync(house, _kit.Contains);
        Assert.Contains("contains itself", _preview.ProblemOf(rooms[0].Id));
        Assert.Contains("Back", _preview.ProblemOf(rooms[0].Id));

        house.Nodes[0].Extras["sublevel"] = new JsonObject { ["level"] = "missing.level.json" };
        _preview.Sync(house, _kit.Contains);
        Assert.Contains("missing", _preview.ProblemOf(rooms[0].Id));
    }

    [Fact]
    public async Task Deleting_a_node_deletes_its_entities()
    {
        await SyncWithModelAsync();
        var parts = _preview.EntitiesOf(Child("Model").Id).ToArray();

        _level.DeleteNode(Child("Model").Id);
        _preview.Sync(_level, _kit.Contains);

        Assert.All(parts, part => Assert.False(_kit.World.World.IsAlive(part)));
        Assert.All(parts, part => Assert.Null(_preview.NodeOf(part)));
    }

    [Fact]
    public void Lights_zones_and_environment_reach_the_scene_and_stay_the_same_until_they_change()
    {
        _preview.Sync(_level, _kit.Contains);
        var data = _kit.World.Scene.CurrentLevelData;
        Assert.NotNull(data);
        Assert.Equal(0.03f, data.Environment?.Fog?.Density);
        var light = Assert.Single(data.Lights);
        Assert.True(Vector3.Distance(new Vector3(10, 3, 0), light.Position) < 1e-4f);
        Assert.Equal(0.5f, Assert.Single(data.Zones).Environment.Fog?.Density);

        Child("Model").Position += Vector3.One;
        _preview.Sync(_level, _kit.Contains);
        Assert.Same(data, _kit.World.Scene.CurrentLevelData);

        _preview.ZonesApply = false;
        _preview.Sync(_level, _kit.Contains);
        Assert.Empty(_kit.World.Scene.CurrentLevelData!.Zones);
        Assert.Single(_preview.Zones);
    }

    [Fact]
    public void Features_have_shapes_that_say_how_big_they_are()
    {
        _preview.Sync(_level, _kit.Contains);

        var lamp = Assert.Single(_preview.Shapes, shape => shape.Node == Child("Lamp").Id);
        Assert.Equal((PreviewShapeKind.Light, 16f, 3f), (lamp.Kind, lamp.Radius, lamp.BrightRadius));
        var mist = Assert.Single(_preview.Shapes, shape => shape.Node == Child("Mist").Id);
        Assert.Equal((PreviewShapeKind.Zone, new Vector3(2, 2.5f, 3)), (mist.Kind, mist.HalfExtents));
        Assert.Equal(PreviewShapeKind.Trigger, Assert.Single(_preview.Shapes, shape => shape.Node == Child("Wind").Id).Kind);
        Assert.Equal(PreviewShapeKind.Place, Assert.Single(_preview.Shapes, shape => shape.Node == _level.Nodes[2].Id).Kind);
    }

    [Fact]
    public void A_node_that_would_not_cook_says_why_and_the_rest_still_shows()
    {
        _preview.Sync(_level, _kit.Contains);

        Assert.Contains("kind", _preview.ProblemOf(_level.Nodes[1].Id));
        Assert.Null(_preview.ProblemOf(Child("Lamp").Id));
        Assert.Equal(3, _preview.EntitiesOf(Child("Crates").Id).Count);
    }

    [Fact]
    public void A_placed_prefab_has_its_components_and_overrides()
    {
        Child("Crates").Extras["overrides"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "Health": { "Current": 5, "Max": 7 } }""");
        _preview.Sync(_level, _kit.Contains);

        var world = _kit.World.World;
        var crates = _preview.EntitiesOf(Child("Crates").Id);
        Assert.Equal(7, world.Store<Health>().Get(crates[0]).Max);
        Assert.False(world.Store<Health>().Has(crates[1]));
        Assert.All(crates, crate => Assert.True(world.Store<RigidBody>().Has(crate)));

        Child("Crates").Extras.Remove("overrides");
        _preview.Sync(_level, _kit.Contains);
        Assert.False(world.Store<Health>().Has(_preview.EntitiesOf(Child("Crates").Id)[0]));
    }

    [Fact]
    public void Turning_shadows_off_reaches_a_placed_prefab_and_turning_them_on_too()
    {
        var node = LevelDocument.Parse("""{ "nodes": [ { "name": "Lamp", "castShadows": false } ] }""", PreviewKit.LevelPath);
        Assert.False(node.Nodes[0].CastShadows);
        Assert.Contains("\"castShadows\": false", node.ToJson());

        Child("Crates").CastShadows = false;
        _preview.Sync(_level, _kit.Contains);
        Assert.All(Shadows(), shadows => Assert.Equal(ShadowCasting.Off, shadows));

        Child("Crates").CastShadows = true;
        _preview.Sync(_level, _kit.Contains);
        Assert.All(Shadows(), shadows => Assert.Equal(ShadowCasting.On, shadows));

        ShadowCasting[] Shadows() =>
            [.. _preview.EntitiesOf(Child("Crates").Id).Select(crate => _kit.World.World.Renderable.Get(crate).Shadows)];
    }

    [Fact]
    public async Task A_prefab_of_the_catalog_shows_like_its_file()
    {
        _level.Assets["published"] = _kit.Crates.ToString();
        Child("Crates").Prefab = "@published";
        await SyncWithModelAsync();
        while (_preview.EntitiesOf(Child("Crates").Id).Count == 0)
        {
            Assert.Null(_preview.ProblemOf(Child("Crates").Id));
            await Task.Delay(1, TestContext.Current.CancellationToken);
            _preview.Sync(_level, _kit.Contains);
        }

        Assert.Equal(3, _preview.EntitiesOf(Child("Crates").Id).Count);
    }

    [Fact]
    public async Task Dynamic_parts_of_a_model_are_bodies_at_rest_and_not_what_others_collide_with()
    {
        var model = Child("Model");
        await SyncWithModelAsync();
        var fixedParts = _preview.Collision.Instances.Count;
        model.Extras["physics"] = new JsonObject { ["dynamicMeshes"] = new JsonObject { ["Orb"] = "metal" } };

        // The names of the meshes come one by one.
        IReadOnlyList<(string Mesh, i32 Count)> meshes;
        while (true)
        {
            var version = _kit.Assets.Version;
            meshes = _preview.MeshesOf(model, _level, _kit.Contains);
            if (meshes.Count == _kit.Shapes.Instances.Count) break;
            await _kit.LoadedAsync(version);
        }

        _preview.Sync(_level, _kit.Contains);
        Assert.Contains(("Orb", 1), meshes);
        var bodies = _kit.World.World.Store<RigidBody>();
        var orb = Assert.Single(_preview.EntitiesOf(model.Id), bodies.Has);
        Assert.Equal((BodyType.Dynamic, SurfaceMaterial.Metal), (bodies.Get(orb).Type, bodies.Get(orb).Material));
        Assert.True(_kit.World.World.Store<Velocity>().Get(orb).Resting);
        Assert.Equal(fixedParts - 1, _preview.Collision.Instances.Count);
    }
}
