using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Engine.Editor.Documents;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Editor;

public sealed class PrefabDocumentTests
{
    [Fact]
    public void PrefabDocument_loads_edits_and_roundtrips_through_PrefabCooker()
    {
        const string sourceJson = """
        // Example prefab with parented child
        {
          "entities": [
            {
              "components": {
                "RigidBody": { "Type": "Static", "Shape": "Box", "Size": [0.5, 0.5, 0.5], "Material": "Wood" }
              }
            },
            {
              "parent": 0,
              "components": {
                "Position": { "Value": [1, 2, 3] },
                "Scale": { "Value": [2, 2, 2] }
              }
            }
          ]
        }
        """;

        var doc = PrefabDocument.Parse(sourceJson);
        Assert.Equal(2, doc.Nodes.Count);
        Assert.Equal(-1, doc.Nodes[0].Parent);
        Assert.Equal(0, doc.Nodes[1].Parent);

        // Edit root transform and verify child world transform inherits it.
        doc.SetLocalTransform(doc.Nodes[0], new Vector3(10, 0, 0), Quaternion.Identity, Vector3.One);
        var (childWorldPos, _, childWorldScale) = doc.ComputeWorldTransform(1);
        Assert.Equal(new Vector3(11, 2, 3), childWorldPos);
        Assert.Equal(new Vector3(2, 2, 2), childWorldScale);

        // The spawner doesn't pass scale on to children, so neither does the preview.
        doc.SetLocalTransform(doc.Nodes[0], new Vector3(10, 0, 0), Quaternion.Identity, new Vector3(5));
        Assert.Equal((new Vector3(11, 2, 3), new Vector3(2, 2, 2)), (doc.ComputeWorldTransform(1).Position, doc.ComputeWorldTransform(1).Scale));
        doc.SetLocalTransform(doc.Nodes[0], new Vector3(10, 0, 0), Quaternion.Identity, Vector3.One);

        // Round-trip through PrefabCooker (UnmappedMemberHandling.Disallow).
        var serialized = doc.ToJson();
        var blobs = new MemoryBlobStore();
        var session = new CookSession(blobs);
        var cooker = new PrefabCooker(session, new Dictionary<AssetId, AssetType>());
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(serialized));
        var cookedId = cooker.Cook(stream, "test-prefab");

        Assert.Equal(AssetId.FromKey("test-prefab/prefab"), cookedId);
        Assert.Single(session.Entries);
    }

    [Fact]
    public void PrefabDocument_prevents_cycles_and_fixes_parent_indices_on_delete()
    {
        var doc = PrefabDocument.CreateEmpty();
        var child = doc.AddNode(0, "Child");
        var grandChild = doc.AddNode(1, "GrandChild");

        // Cycle must be rejected.
        Assert.False(doc.ReparentNode(0, 2));
        Assert.False(doc.ReparentNode(1, 2));

        // Deleting node 1 (Child) reparents GrandChild to 0 (Root).
        Assert.True(doc.DeleteNode(1));
        Assert.Equal(2, doc.Nodes.Count);
        Assert.Equal(grandChild.Id, doc.Nodes[1].Id);
        Assert.Equal(0, doc.Nodes[1].Parent);
    }
}
