using System.Numerics;
using Engine.Editor.Documents;
using Engine.Editor.Workspace;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Xunit;

namespace Tests.Editor;

public sealed class PrefabShadowSyncTests : IDisposable
{
    private readonly PreviewKit _kit = new();
    private readonly PrefabShadowSync _preview;

    public PrefabShadowSyncTests() => _preview = new PrefabShadowSync(_kit.World, _kit.Assets);

    public void Dispose() => _kit.Dispose();

    private static PrefabDocument Containing(string prefab) => PrefabDocument.Parse($$"""
        { "entities": [ {}, { "parent": 0, "prefab": "{{prefab}}", "components": { "Position": { "Value": [0, 0, 5] }, "Health": { "Current": 5, "Max": 7 } } } ] }
        """, Path.Combine(EditorPaths.FindContentRoot(), "Props", "test.prefab.json"));

    private Vector3[] Shown(PrefabDocument document) =>
        [.. _preview.EntitiesOf(document.Nodes[1].Id).Select(entity => _kit.World.World.Position.Get(entity).Value)];

    [Fact]
    public void A_contained_prefab_is_shown_whole_and_belongs_to_its_node()
    {
        var document = Containing("crate-stack.prefab.json");
        document.SetLocalTransform(document.Nodes[0], new Vector3(100, 0, 0), Quaternion.Identity, Vector3.One);
        _preview.Sync(document, _kit.Contains);

        Assert.Null(_preview.ProblemOf(document.Nodes[1].Id));
        Assert.Equal([new Vector3(100, 0, 5), new Vector3(101.05f, 0, 5.1f), new Vector3(100.5f, 1, 5)], Shown(document));
        var crates = _preview.EntitiesOf(document.Nodes[1].Id);
        Assert.Equal(7, _kit.World.World.Store<Health>().Get(crates[0]).Max);
        Assert.All(crates, crate => Assert.True(_kit.World.World.Store<RigidBody>().Has(crate)));

        document.Nodes[1].Prefab = null;
        _preview.Sync(document, _kit.Contains);
        Assert.Single(_preview.EntitiesOf(document.Nodes[1].Id));
    }

    [Fact]
    public async Task A_contained_prefab_of_the_catalog_shows_once_it_is_there()
    {
        var document = Containing(_kit.Crates.ToString());
        var version = _kit.Assets.Version;
        _preview.Sync(document, _kit.Contains);
        Assert.Empty(_preview.EntitiesOf(document.Nodes[1].Id));

        await _kit.LoadedAsync(version);
        _preview.Sync(document, _kit.Contains);
        Assert.Equal(3, Shown(document).Length);
    }

    [Fact]
    public void A_prefab_that_is_missing_is_a_problem_of_its_node()
    {
        var document = Containing("no-such.prefab.json");
        _preview.Sync(document, _kit.Contains);
        Assert.Contains("no-such", _preview.ProblemOf(document.Nodes[1].Id));
    }

    [Fact]
    public void Containing_a_prefab_survives_a_round_trip_and_a_duplicate()
    {
        var document = Containing("crate-stack.prefab.json");
        document.DuplicateNode(1);
        var read = PrefabDocument.Parse(document.ToJson());
        Assert.Equal([null, "crate-stack.prefab.json", "crate-stack.prefab.json"], read.Nodes.Select(node => node.Prefab));
    }
}
