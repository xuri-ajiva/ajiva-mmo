using System.Numerics;
using Client.Editor.Assets;
using Client.Editor.Documents;
using Client.Editor.Workspace;
using Common.Assets;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Client.Editor.Tests;

public sealed class LevelDocumentTests
{
    [Fact]
    public void LevelDocument_parses_edits_and_roundtrips_physics_test_preserving_extras()
    {
        const string sample = """
        // Sample level
        {
          "assets": { "cube": "../Props/cube.obj" },
          "physicsMaterials": { "stone": { "density": 2500, "friction": 0.7, "restitution": 0.05 } },
          "environment": { "fog": { "enabled": false } },
          "nodes": [
            { "name": "Below", "position": [0, -40, 0], "trigger": { "size": [2000, 20, 2000], "delete": true } },
            { "name": "Ground", "position": [0, -1, 0], "scale": [160, 2, 160], "mesh": "@cube#mesh/Cube", "channels": "solid", "tags": ["indoor"], "physics": { "body": "static", "material": "stone" } }
          ]
        }
        """;

        var doc = LevelDocument.Parse(sample);
        Assert.Equal(2, doc.Nodes.Count);
        Assert.Equal("../Props/cube.obj", doc.Assets["cube"]);
        Assert.Contains("trigger", doc.Nodes[0].Extras.Keys);
        Assert.Contains("physics", doc.Nodes[1].Extras.Keys);
        Assert.Single(doc.Nodes[1].Tags, "indoor");

        // Edit and add a child node.
        var child = doc.AddNode(doc.Nodes[1], "Crate");
        child.Position = new Vector3(2, 3, 4);

        var roundTripped = LevelDocument.Parse(doc.ToJson());
        Assert.Equal(2, roundTripped.Nodes.Count);
        Assert.Single(roundTripped.Nodes[1].Children);
        Assert.Equal("Crate", roundTripped.Nodes[1].Children[0].Name);
        Assert.Equal(new Vector3(2, 3, 4), roundTripped.Nodes[1].Children[0].Position);
        Assert.Contains("trigger", roundTripped.Nodes[0].Extras.Keys);
        Assert.Contains("physics", roundTripped.Nodes[1].Extras.Keys);
    }

    [Fact]
    public void A_new_level_has_ground_that_cooks()
    {
        using var folder = new TemporaryFolder();
        var project = folder.Copy(EditorPaths.FindResourcesRoot(), AssetProject.FileName, "Props/cube.obj", "Props/cube.mtl",
            "Props/shapes.obj", "Props/shapes.mtl");
        var path = Path.Combine(project, "Levels", "new.level.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        LevelDocument.CreateEmpty().Save(path);

        var session = new CookSession(new MemoryBlobStore());
        SourceCook.Cook(session, new SourceCookInput(path), new Dictionary<AssetId, AssetType>(), _ => throw new InvalidOperationException("Nothing is published."), NullLogger.Instance);

        Assert.Contains(session.Entries, entry => entry.Id == AssetId.FromKey("new/level"));
    }

    [Fact]
    public void A_folder_cooks_with_levels_and_prefabs_that_are_in_others()
    {
        using var folder = new TemporaryFolder();
        void Write(string file, string json) => File.WriteAllText(Path.Combine(folder.Path, file), json);
        Write("a.prefab.json", """{ "entities": [ { "prefab": "b.prefab.json" } ] }""");
        Write("b.prefab.json", """{ "entities": [ {} ] }""");
        Write("house.level.json", """
            {
              "nodes": [
                { "sublevel": { "level": "room.level.json", "embedded": true } },
                { "sublevel": { "level": "room.level.json" } }
              ]
            }
            """);
        Write("room.level.json", """{ "nodes": [ { "prefab": "a.prefab.json" } ] }""");

        var session = new CookSession(new MemoryBlobStore());
        SourceCook.Cook(session, new SourceCookInput(folder.Path), new Dictionary<AssetId, AssetType>(),
            _ => throw new InvalidOperationException("Nothing is published."), NullLogger.Instance);
        Assert.Equal(["a", "b", "house", "room"], session.Entries.Select(entry => entry.Name).Order());
    }

    [Fact]
    public void What_has_a_copy_of_a_part_is_cooked_again_with_it()
    {
        using var folder = new TemporaryFolder();
        void Write(string file, string json) => File.WriteAllText(Path.Combine(folder.Path, file), json);
        void WriteRoom(i32 at) => Write("room.level.json", $$"""{ "nodes": [ { "name": "Door", "position": [{{at}}, 0, 0], "marker": "door" } ] }""");
        WriteRoom(1);
        Write("house.level.json", """{ "nodes": [ { "sublevel": { "level": "room.level.json", "embedded": true } } ] }""");
        Write("town.level.json", """{ "assets": { "house": "house.level.json" }, "nodes": [ { "children": [ { "sublevel": { "level": "@house", "embedded": true } } ] } ] }""");
        Write("broken.level.json", """{ "nodes": [ { "sublevel": { "level": "room.level.json", "embedded": true } } ] }""");
        Write("streams.level.json", """{ "nodes": [ { "sublevel": { "level": "room.level.json" } } ] }""");
        Write("other.level.json", """{ "nodes": [ { "marker": "door" } ] }""");
        var before = Cook("", []);

        Write("unpublished.level.json", """{ "nodes": [ { "sublevel": { "level": "room.level.json", "embedded": true } } ] }""");
        Write("broken.level.json", """{ "nodes": [ { "sublevel": { "level": "room.level.json", "embedded": true } }, { "prefab": "gone.prefab.json" } ] }""");
        WriteRoom(2);
        var after = Cook("room.level.json", before);

        Assert.Equal(["house", "room", "town"], after.Select(entry => entry.Name).Order());
        Assert.All(after, entry => Assert.False(entry.HasSameContent(before.Single(old => old.Id == entry.Id))));

        IReadOnlyCollection<AssetEntry> Cook(string file, IReadOnlyCollection<AssetEntry> published) =>
            CookIn(Path.Combine(folder.Path, file), published);
    }

    [Fact]
    public void What_has_a_copy_of_a_prefab_is_cooked_again_with_it()
    {
        using var folder = new TemporaryFolder();
        void Write(string file, string json) => File.WriteAllText(Path.Combine(folder.Path, file), json);
        Write("a.prefab.json", """{ "entities": [ { "components": { "Health": { "Current": 1, "Max": 1 } } } ] }""");
        Write("b.prefab.json", """{ "entities": [ { "prefab": "a.prefab.json" } ] }""");
        Write("copies.level.json", """{ "nodes": [ { "prefab": "b.prefab.json", "channels": "solid" } ] }""");
        Write("spawns.level.json", """{ "nodes": [ { "prefab": "b.prefab.json" } ] }""");
        var before = CookIn(folder.Path, []);

        Write("a.prefab.json", """{ "entities": [ { "components": { "Health": { "Current": 2, "Max": 2 } } } ] }""");
        var after = CookIn(Path.Combine(folder.Path, "a.prefab.json"), before);

        Assert.Equal(["a", "b", "copies"], after.Select(entry => entry.Name).Order());
        Assert.False(after.Single(entry => entry.Name == "b").HasSameContent(before.Single(entry => entry.Name == "b")));
    }

    private static IReadOnlyCollection<AssetEntry> CookIn(string path, IReadOnlyCollection<AssetEntry> published)
    {
        var session = new CookSession(new MemoryBlobStore());
        SourceCook.Cook(session, new SourceCookInput(path), published.ToDictionary(entry => entry.Id, entry => entry.Type),
            _ => throw new InvalidOperationException("Everything is read from its file."), NullLogger.Instance);
        return session.Entries;
    }

    [Theory]
    [InlineData("Props/crate-stack.prefab.json")]
    [InlineData("Levels/lantern-hall.level.json")]
    public void Prefabs_and_levels_cook_from_the_project_they_are_in(string file) =>
        Assert.Equal(Path.GetFullPath(EditorPaths.FindResourcesRoot()),
            SourceCook.SourceFolder(new SourceCookInput(Path.Combine(EditorPaths.FindResourcesRoot(), file))));
}
