using System.Numerics;
using Engine.Editor.Assets;
using Engine.Editor.Documents;
using Engine.Editor.Workspace;
using Engine.Common.Core.Assets;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Editor;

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
        var project = folder.Copy(EditorPaths.FindContentRoot(), AssetProject.FileName, "Props/cube.obj", "Props/cube.mtl",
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
    public void A_folder_cooks_with_its_sounds_and_a_sound_by_either_of_its_files()
    {
        using var folder = new TemporaryFolder();
        var wav = Path.Combine(folder.Path, "Sounds", "Shot.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
        File.WriteAllBytes(wav, WavFile.Write([0.5f, -0.5f], 48000, 1));
        var settings = Path.ChangeExtension(wav, ".sound.json");
        File.WriteAllText(settings, """{ "near": 5, "far": 250 }""");
        File.WriteAllText(Path.Combine(folder.Path, AssetProject.FileName), """{ "name": "test" }""");

        var cooked = CookIn(folder.Path, []);
        Assert.Equal(SoundCooker.IdOf(Path.GetFileName(folder.Path), "Sounds/Shot.wav"), Assert.Single(cooked).Id);
        foreach (var path in (string[])[wav, settings]) Assert.True(Assert.Single(CookIn(path, [])).HasSameContent(cooked.First()));
    }

    [Fact]
    public void Only_levels_with_a_copy_of_a_prefab_are_cooked_again_with_it()
    {
        using var folder = new TemporaryFolder();
        void Write(string file, string json) => File.WriteAllText(Path.Combine(folder.Path, file), json);
        void WriteLamp(i32 height) => Write("lamp.prefab.json", $$"""{ "entities": [ {}, { "parent": 0, "components": { "Position": { "Value": [0, {{height}}, 0] } } } ] }""");
        WriteLamp(1);
        Write("post.prefab.json", """{ "entities": [ { "prefab": "lamp.prefab.json" } ] }""");
        Write("copies.level.json", """{ "nodes": [ { "prefab": "post.prefab.json", "channels": "solid" } ] }""");
        Write("broken.level.json", """{ "nodes": [ { "prefab": "post.prefab.json", "channels": "solid" } ] }""");
        Write("spawns.level.json", """{ "nodes": [ { "prefab": "post.prefab.json" } ] }""");
        Write("contains.level.json", """{ "nodes": [ { "sublevel": { "level": "copies.level.json", "embedded": true } } ] }""");
        var before = CookIn(folder.Path, []);

        Write("unpublished.level.json", """{ "nodes": [ { "prefab": "post.prefab.json", "channels": "solid" } ] }""");
        Write("broken.level.json", """{ "nodes": [ { "prefab": "post.prefab.json", "channels": "solid" }, { "prefab": "gone.prefab.json" } ] }""");
        WriteLamp(2);
        Assert.Equal(["copies", "lamp"], CookIn(Path.Combine(folder.Path, "lamp.prefab.json"), before).Select(entry => entry.Name).Order());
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
        Assert.Equal(Path.GetFullPath(EditorPaths.FindContentRoot()),
            SourceCook.SourceFolder(new SourceCookInput(Path.Combine(EditorPaths.FindContentRoot(), file))));
}
