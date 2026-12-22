using System.Numerics;
using System.Text.Json.Nodes;
using Client.Editor.Documents;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using Xunit;

namespace Client.Editor.Tests;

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
