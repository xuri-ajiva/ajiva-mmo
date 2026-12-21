using System.Numerics;
using System.Text.Json.Nodes;
using Client.Editor.Documents;
using Client.Editor.Workspace;
using Xunit;

namespace Client.Editor.Tests;

/// <summary>Saving a level or prefab keeps its comments and layout.</summary>
public sealed class SourceJsonTests
{
    private const string Level = """
        // About the level
        {
          "assets": {
            "cube":   "../Props/cube.obj", // the only one
            "shapes": "../Props/shapes.obj"
          },

          "nodes": [
            // The ground
            { "name": "Ground", "position": [0, 0, 0], "rotation": [25, 0, 0], "scale": [2, 1.0, 2] },
            /* A lamp
               over it */
            {
              "name": "Lamp",
              "position": [0, 3.25, 0],
              "light": { "color": [1.0, 0.62, 0.24], "radius": 16.0 }, // warm
              "tags": ["lantern"]
            }
            // nothing after it
          ]
        }

        """;

    public static TheoryData<string> Sources =>
        [.. Directory.EnumerateFiles(EditorPaths.FindResourcesRoot(), "*.level.json", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(EditorPaths.FindResourcesRoot(), "*.prefab.json", SearchOption.AllDirectories))];

    [Theory]
    [MemberData(nameof(Sources))]
    public void An_unchanged_file_is_written_as_it_was(string path)
    {
        var text = File.ReadAllText(path);
        var written = path.EndsWith(".level.json") ? LevelDocument.Load(path).ToJson() : PrefabDocument.Load(path).ToJson();
        Assert.Equal(text, written);
    }

    [Fact]
    public void An_edit_changes_only_its_line()
    {
        var doc = LevelDocument.Parse(Level);
        doc.Nodes[1].Position = new Vector3(0, 4, 0);
        Assert.Equal(Level.Replace("[0, 3.25, 0]", "[0, 4, 0]"), doc.ToJson());
    }

    [Fact]
    public void An_edit_in_a_one_line_object_keeps_it_on_one_line()
    {
        var doc = LevelDocument.Parse(Level);
        doc.Nodes[1].Extras["light"]!["radius"] = 20f;
        Assert.Equal(Level.Replace("\"radius\": 16.0", "\"radius\": 20"), doc.ToJson());
    }

    [Fact]
    public void Added_and_deleted_nodes_leave_the_others_alone()
    {
        var doc = LevelDocument.Parse(Level);
        doc.DeleteNode(doc.Nodes[0].Id);
        doc.AddNode(null, "New").Channels = null;
        var ground = "    // The ground\n    { \"name\": \"Ground\", \"position\": [0, 0, 0], \"rotation\": [25, 0, 0], \"scale\": [2, 1.0, 2] },\n";
        var expected = Level.ReplaceLineEndings("\n").Replace(ground, "")
            .Replace("      \"tags\": [\"lantern\"]\n    }\n", "      \"tags\": [\"lantern\"]\n    },\n    { \"name\": \"New\" }\n");
        Assert.Equal(expected, doc.ToJson().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Children_of_a_one_line_node_get_their_own_lines()
    {
        var doc = LevelDocument.Parse(Level);
        doc.AddNode(doc.Nodes[0], "Child").Channels = null;
        Assert.Contains("        { \"name\": \"Child\" }", doc.ToJson());
        Assert.Contains("// The ground", doc.ToJson());
    }

    [Fact]
    public void Windows_line_endings_stay()
    {
        var source = Level.ReplaceLineEndings("\r\n");
        var doc = LevelDocument.Parse(source);
        doc.Nodes[1].Position = Vector3.One;
        Assert.DoesNotContain("\n", doc.ToJson().Replace("\r\n", ""));
    }

    [Fact]
    public void A_new_document_is_compact()
    {
        var written = SourceJson.Write(new JsonObject
        {
            ["entities"] = new JsonArray(new JsonObject { ["parent"] = 0, ["size"] = new JsonArray(1, 2, 3) }),
        }, null);
        Assert.Equal("{\n  \"entities\": [\n    { \"parent\": 0, \"size\": [1, 2, 3] }\n  ]\n}\n", written);
    }

    [Fact]
    public void Large_whole_numbers_are_told_apart()
    {
        Assert.Contains("16777217", SourceJson.Write(new JsonObject { ["seed"] = 16777217 }, "{ \"seed\": 16777216 }"));
    }
}
