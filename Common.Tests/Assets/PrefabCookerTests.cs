using System.Numerics;
using System.Text;
using Common.Assets;
using Common.Ecs;
using MemoryPack;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

public sealed class PrefabCookerTests
{
    private static readonly AssetId Mesh = AssetId.FromKey("props/cube/mesh/0/Cube");
    private static readonly AssetId Material = AssetId.FromKey("props/cube/material/Crate");

    private static readonly AssetCatalog Catalog = new(1, [
        new AssetEntry(Mesh, AssetType.Mesh, "Cube", [], []),
        new AssetEntry(Material, AssetType.Material, "Crate", [], []),
    ]);

    private static (CookSession Session, AssetId Id) Cook(string json)
    {
        var session = new CookSession(new MemoryBlobStore());
        var id = new PrefabCooker(session, Catalog).Cook(new MemoryStream(Encoding.UTF8.GetBytes(json)), "box");
        return (session, id);
    }

    [Fact]
    public void A_prefab_is_cooked_with_its_components_and_dependencies()
    {
        var (session, id) = Cook("""
            { "entities": [
                { "components": {
                    "Velocity": { "Angular": [0, 0, 1] },
                    // Comments are allowed in sources.
                    "renderable": { "mesh": "props/cube/mesh/0/Cube", "Material": "props/cube/material/Crate" } } },
                { "parent": 0, "components": {
                    "Common.Ecs.Position": { "Value": [0, 1, 0], "Level": 2 },
                    "Rotation": { "Value": [0, 0, 0, 2] } } } ] }
            """);

        Assert.Equal(AssetId.FromKey("box/prefab"), id);
        var entry = Assert.Single(session.Entries);
        Assert.Equal(AssetType.Prefab, entry.Type);
        var blob = Assert.Single(entry.Blobs);
        Assert.Equal(AssetChannels.Logic, blob.Channel);
        Assert.Equal(
            [
                new AssetDependency(Mesh, AssetChannels.Render | AssetChannels.Collision),
                new AssetDependency(Material, AssetChannels.Render),
            ],
            entry.Dependencies.OrderBy(d => d.Id == Material));

        using var reader = session.Store.OpenRead(blob.Hash)!;
        var prefab = MemoryPackSerializer.Deserialize<PrefabData>(ReadAll(reader))!;
        Assert.Equal(-1, prefab.Entities[0].Parent);
        Assert.Equal(0, prefab.Entities[1].Parent);
        var renderable = prefab.Entities[0].Components.Single(c => c.Type == Renderable.ComponentTypeId);
        Assert.Equal(new Renderable { Mesh = Mesh, Material = Material },
            ComponentSerializer.Read<Renderable>(renderable.Data));
        var position = prefab.Entities[1].Components.Single(c => c.Type == Position.ComponentTypeId);
        Assert.Equal(new Position(Vector3.UnitY) { Level = 2 }, ComponentSerializer.Read<Position>(position.Data));
        var rotation = prefab.Entities[1].Components.Single(c => c.Type == Rotation.ComponentTypeId);
        Assert.Equal(Quaternion.Identity, ComponentSerializer.Read<Rotation>(rotation.Data).Value);
    }

    private static u8[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    [Theory]
    [InlineData("""{ "entities": [ { "components": { "Velocty": {} } } ] }""", "Velocty")]
    [InlineData("""{ "entities": [ { "components": { "Velocity": { "Angualr": [0, 0, 1] } } } ] }""", "Angualr")]
    [InlineData("""{ "entities": [ { "components": { "Velocity": { "Angular": [0, 1] } } } ] }""", "3 numbers")]
    [InlineData("""{ "entities": [ { "components": { "NetState": {} } } ] }""", "NetState")]
    [InlineData("""{ "entities": [ { "components": { "Renderable": { "Mesh": "props/missing" } } } ] }""", "props/missing")]
    [InlineData("""{ "entities": [ { "parent": 3 } ] }""", "parent 3")]
    [InlineData("""{ "entities": [] }""", "no entities")]
    public void Broken_sources_are_rejected_with_a_message_that_names_the_problem(string json, string expected)
    {
        var error = Assert.Throws<InvalidDataException>(() => Cook(json));
        Assert.Contains(expected, error.Message);
    }
}
