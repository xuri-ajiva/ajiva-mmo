using System.Numerics;
using Client.Editor.Documents;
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
}
