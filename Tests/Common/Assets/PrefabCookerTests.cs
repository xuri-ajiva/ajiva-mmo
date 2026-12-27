using System.Numerics;
using System.Text;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class PrefabCookerTests
{
    private static readonly AssetId Mesh = AssetId.FromKey("props/cube/mesh/0/Cube");
    private static readonly AssetId Material = AssetId.FromKey("props/cube/material/Crate");

    private static readonly Dictionary<AssetId, AssetType> Known = new()
    {
        [Mesh] = AssetType.Mesh,
        [Material] = AssetType.Material,
    };

    private static (CookSession Session, AssetId Id) Cook(string json)
    {
        var session = new CookSession(new MemoryBlobStore());
        var id = new PrefabCooker(session, Known).Cook(new MemoryStream(Encoding.UTF8.GetBytes(json)), "box");
        return (session, id);
    }

    [Fact]
    public void A_prefab_is_cooked_with_its_components_and_dependencies()
    {
        var (session, id) = Cook("""
            { "entities": [
                { "components": {
                    "Velocity": { "Angular": [0, 0, 1] },
                    "RigidBody": { "Type": "Dynamic", "Shape": "Capsule", "Size": [0.5, 1, 0], "Material": "Ice" },
                    // Comments are allowed in sources.
                    "renderable": { "mesh": "props/cube/mesh/0/Cube", "Material": "props/cube/material/Crate" } } },
                { "parent": 0, "components": {
                    "Engine.Common.Core.Ecs.Position": { "Value": [0, 1, 0], "Level": 2 },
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

        var prefab = MemoryPackSerializer.Deserialize<PrefabData>(BlobContent.Read(session.Store, blob))!;
        Assert.Equal(-1, prefab.Entities[0].Parent);
        Assert.Equal(0, prefab.Entities[1].Parent);
        var renderable = prefab.Entities[0].Components.Single(c => c.Type == Renderable.ComponentTypeId);
        Assert.Equal(new Renderable { Mesh = Mesh, Material = Material },
            ComponentTypes.Get<Renderable>().Read(renderable.Data));
        var body = prefab.Entities[0].Components.Single(c => c.Type == RigidBody.ComponentTypeId);
        Assert.Equal(new RigidBody
            {
                Type = BodyType.Dynamic, Shape = ColliderShape.Capsule, Size = new Vector3(0.5f, 1, 0),
                Material = SurfaceMaterial.Ice,
            },
            ComponentTypes.Get<RigidBody>().Read(body.Data));
        var position = prefab.Entities[1].Components.Single(c => c.Type == Position.ComponentTypeId);
        Assert.Equal(new Position(Vector3.UnitY) { Level = 2 }, ComponentTypes.Get<Position>().Read(position.Data));
        var rotation = prefab.Entities[1].Components.Single(c => c.Type == Rotation.ComponentTypeId);
        Assert.Equal(Quaternion.Identity, ComponentTypes.Get<Rotation>().Read(rotation.Data).Value);
    }

    private static readonly VertexLayout Layout = new(60,
    [
        new("Position", VertexElementFormat.Float32x3, 0),
        new("Tex0Coord", VertexElementFormat.Float32x2, 12),
        new("Tex1Coord", VertexElementFormat.Float32x2, 20),
        new("Normal", VertexElementFormat.Float32x3, 28),
        new("Tangent", VertexElementFormat.Float32x4, 44),
    ]);

    /// <summary>A source folder <c>Kit</c> holding <c>box.obj</c> (mesh Box, material Red), and a model outside it.</summary>
    private sealed class Kit : IDisposable
    {
        private readonly string _parent = Path.Combine(Path.GetTempPath(), "ajiva-prefab-" + Guid.NewGuid().ToString("N"));
        public readonly string Folder;

        public Kit()
        {
            Folder = Path.Combine(_parent, "Kit");
            Directory.CreateDirectory(Folder);
            const string box = """
                mtllib box.mtl
                o Box
                v 0 0 0
                v 1 0 0
                v 1 1 0
                v 0 1 0
                vn 0 0 1
                usemtl Red
                f 1//1 2//1 3//1 4//1
                """;
            File.WriteAllText(Path.Combine(Folder, "box.obj"), box);
            File.WriteAllLines(Path.Combine(Folder, "box.mtl"), ["newmtl Red", "Kd 1 0 0"]);
            File.WriteAllText(Path.Combine(_parent, "outside.obj"), box);
        }

        public void Write(string file, string json) => File.WriteAllText(Path.Combine(Folder, file), json);

        public AssetId Cook(CookSession session, string json, bool withModels = true,
            Func<AssetId, PrefabData>? published = null)
        {
            var models = withModels
                ? new ModelSources(session, new SourceFiles(Folder), null, new ModelCookOptions("", Layout),
                    NullLogger.Instance)
                : null;
            return new PrefabCooker(session, Known, models, published)
                .Cook(new MemoryStream(Encoding.UTF8.GetBytes(json)), "kit-prefab", Folder);
        }

        public void Dispose() => Directory.Delete(_parent, recursive: true);
    }

    [Fact]
    public async Task A_prefab_that_is_stored_packed_can_be_contained_in_another()
    {
        var session = new CookSession(new MemoryBlobStore());
        var cooker = new PrefabCooker(session, Known);
        var row = cooker.Cook(Json($$"""{ "entities": [ {{string.Join(", ", Enumerable.Repeat("{}", 500))}} ] }"""), "row");
        Assert.True(Assert.Single(session.Entries).Blobs[0].IsPacked);

        var rows = cooker.Cook(Json($$"""{ "entities": [ { "prefab": "{{row}}" }, { "prefab": "{{row}}" } ] }"""), "rows");

        var loaded = await PrefabAssets.LoadAsync(new CookedSource(session), rows, 0, TestContext.Current.CancellationToken);
        Assert.Equal(1000, loaded.Prefab.Entities.Count);

        static MemoryStream Json(string json) => new(Encoding.UTF8.GetBytes(json));
    }

    [Fact]
    public async Task A_prefab_can_contain_the_files_of_others()
    {
        using var kit = new Kit();
        kit.Write("lamp.prefab.json", """{ "entities": [ { "components": { "Renderable": { "Mesh": "box.obj#mesh/Box", "Material": "box.obj#material/Red" } } } ] }""");
        kit.Write("post.prefab.json", """{ "entities": [ {}, { "parent": 0, "prefab": "lamp.prefab.json", "components": { "Position": { "Value": [0, 3, 0] } } } ] }""");
        var session = new CookSession(new MemoryBlobStore());
        var id = kit.Cook(session, """{ "entities": [ { "prefab": "post.prefab.json" }, { "parent": 0, "prefab": "lamp.prefab.json" } ] }""");

        AssetId lamp = PrefabCooker.IdOf("lamp"), post = PrefabCooker.IdOf("post");
        Assert.Equal(new HashSet<AssetId> { id, lamp, post },
            session.Entries.Where(entry => entry.Type == AssetType.Prefab).Select(entry => entry.Id).ToHashSet());
        Assert.Equal([new AssetDependency(post, AssetChannels.All), new AssetDependency(lamp, AssetChannels.All)],
            session.Entries.Single(entry => entry.Id == id).Dependencies);

        var loaded = await PrefabAssets.LoadAsync(new CookedSource(session), id, 0, TestContext.Current.CancellationToken);
        Assert.Equal(new HashSet<AssetId> { id, lamp, post }, loaded.Assets);
        Assert.Equal(3, loaded.Content.Count);
        var prefab = loaded.Prefab;
        Assert.Equal([-1, 0, 0], prefab.Entities.Select(entity => entity.Parent));
        Assert.Equal(new Vector3(0, 3, 0), PrefabSpawner.LocalPlace(prefab.Entities[1].Components).Position);
        Assert.Contains(prefab.Entities[2].Components, component => component.Type == Renderable.ComponentTypeId);
    }

    [Fact]
    public async Task A_prefab_has_the_latest_version_of_what_it_contains()
    {
        using var kit = new Kit();
        void WriteLamp(i32 health) => kit.Write("lamp.prefab.json",
            $$"""{ "entities": [ { "components": { "Health": { "Current": {{health}}, "Max": 9 } } } ] }""");
        WriteLamp(1);
        kit.Write("post.prefab.json", """{ "entities": [ {}, { "parent": 0, "prefab": "lamp.prefab.json" } ] }""");
        var store = new MemoryBlobStore();
        var session = new CookSession(store);
        var id = kit.Cook(session, """{ "entities": [ { "prefab": "post.prefab.json" } ] }""");
        var before = session.BuildCatalog(null);
        Assert.Equal(1, await HealthIn(before));

        WriteLamp(2);
        var lamp = new CookSession(store);
        new PrefabCooker(lamp, Known).Cook(Path.Combine(kit.Folder, "lamp.prefab.json"), "lamp");
        Assert.Single(lamp.Entries);
        Assert.Equal(2, await HealthIn(lamp.BuildCatalog(before)));

        async Task<i32> HealthIn(AssetCatalog catalog)
        {
            var loaded = await PrefabAssets.LoadAsync(new CookedSource(store, catalog), id, 0, TestContext.Current.CancellationToken);
            var health = loaded.Prefab.Entities.SelectMany(entity => entity.Components).Single(component => component.Type == Health.ComponentTypeId);
            return (i32)ComponentTypes.Get<Health>().Read(health.Data).Current;
        }
    }

    [Fact]
    public async Task A_prefab_only_loads_with_the_prefabs_it_depends_on()
    {
        var store = new MemoryBlobStore();
        AssetId a = PrefabCooker.IdOf("a"), b = PrefabCooker.IdOf("b");
        // The catalog refuses prefabs that contain each other, also when each was fine on its own.
        Assert.Throws<InvalidDataException>(() => new AssetCatalog(1, [Containing(a, b, b), Containing(b, a, a)]));

        var catalog = new AssetCatalog(1, [Containing(a, a)]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PrefabAssets.LoadAsync(new CookedSource(store, catalog), a, 0, TestContext.Current.CancellationToken));

        AssetEntry Containing(AssetId id, AssetId other, params AssetId[] dependencies) => new(id, AssetType.Prefab, id.ToString(),
            [new CookSession(store).WriteBlob(AssetChannels.Logic, 0, MemoryPackSerializer.Serialize(new PrefabData([new(-1, [], other)])))],
            [.. dependencies.Select(dependency => new AssetDependency(dependency, AssetChannels.All))]);
    }

    [Fact]
    public void A_prefab_can_contain_a_published_one()
    {
        using var kit = new Kit();
        var lamp = AssetId.FromKey("lamp/prefab");
        var data = new PrefabData([new(-1, [PrefabComponent.Of(new Renderable { Mesh = Mesh })])]);
        Known[lamp] = AssetType.Prefab;
        var session = new CookSession(new MemoryBlobStore());
        var source = $$"""{ "entities": [ { "prefab": "{{lamp}}" } ] }""";
        kit.Cook(session, source, published: _ => data);
        Assert.Equal([new AssetDependency(lamp, AssetChannels.All)], Assert.Single(session.Entries).Dependencies);

        Assert.Throws<InvalidDataException>(() => kit.Cook(new CookSession(new MemoryBlobStore()), source));
    }

    [Fact]
    public void A_prefab_that_contains_itself_does_not_cook()
    {
        using var kit = new Kit();
        kit.Write("a.prefab.json", """{ "entities": [ { "prefab": "b.prefab.json" } ] }""");
        kit.Write("b.prefab.json", """{ "entities": [ { "prefab": "a.prefab.json" } ] }""");
        var error = Assert.Throws<InvalidDataException>(() =>
            kit.Cook(new CookSession(new MemoryBlobStore()), """{ "entities": [ { "prefab": "a.prefab.json" } ] }"""));
        Assert.Contains("contains itself", error.Message);
        Assert.Throws<InvalidDataException>(() =>
            kit.Cook(new CookSession(new MemoryBlobStore()), """{ "entities": [ { "prefab": "kit-prefab/prefab" } ] }"""));
        Assert.Throws<InvalidDataException>(() =>
            kit.Cook(new CookSession(new MemoryBlobStore()), """{ "entities": [ { "prefab": "missing.prefab.json" } ] }"""));
    }

    [Fact]
    public void Model_files_a_prefab_names_are_cooked_once_into_the_same_session()
    {
        using var kit = new Kit();
        var session = new CookSession(new MemoryBlobStore());
        const string box = """{ "Renderable": { "Mesh": "box.obj#mesh/Box", "Material": "box.obj#material/Red" } }""";
        var id = kit.Cook(session, $$"""{ "entities": [ { "components": {{box}} }, { "parent": 0, "components": {{box}} } ] }""");

        // Keyed below the folder name, as cooking box.obj on its own with --key kit/box would.
        AssetId mesh = AssetId.FromKey("kit/box/mesh/0/Box"), material = AssetId.FromKey("kit/box/material/Red");
        var prefab = session.Entries.Single(entry => entry.Id == id);
        Assert.Equal(
            [new AssetDependency(mesh, AssetChannels.Render | AssetChannels.Collision), new AssetDependency(material, AssetChannels.Render)],
            prefab.Dependencies.OrderBy(d => d.Id == material));
        Assert.Equal(AssetType.Mesh, session.Entries.Single(entry => entry.Id == mesh).Type);
        Assert.Equal(AssetType.Material, session.Entries.Single(entry => entry.Id == material).Type);
    }

    [Theory]
    [InlineData("box.obj#mesh/Nope", true, "no mesh/Nope")]
    [InlineData("missing.obj#mesh/Box", true, "does not exist")]
    [InlineData("../outside.obj#mesh/Box", true, "outside the source folder")]
    [InlineData("box.obj#mesh/Box", false, "no source folder")]
    public void Bad_model_references_are_rejected(string reference, bool withModels, string expected)
    {
        using var kit = new Kit();
        var error = Assert.Throws<InvalidDataException>(() => kit.Cook(new CookSession(new MemoryBlobStore()),
            $$"""{ "entities": [ { "components": { "Renderable": { "Mesh": "{{reference}}" } } } ] }""", withModels));
        Assert.Contains(expected, error.Message);
    }

    [Theory]
    [InlineData("""{ "entities": [ { "components": { "Velocty": {} } } ] }""", "Velocty")]
    [InlineData("""{ "entities": [ { "components": { "Velocity": { "Angualr": [0, 0, 1] } } } ] }""", "Angualr")]
    [InlineData("""{ "entities": [ { "components": { "Velocity": { "Angular": [0, 1] } } } ] }""", "3 numbers")]
    [InlineData("""{ "entities": [ { "components": { "NetState": {} } } ] }""", "NetState")]
    [InlineData("""{ "entities": [ { "components": { "RigidBody": { "Shape": "Cone" } } } ] }""", "Shape")]
    [InlineData("""{ "entities": [ { "components": { "Renderable": { "Mesh": "props/missing" } } } ] }""", "props/missing")]
    [InlineData("""{ "entities": [ { "parent": 3 } ] }""", "parent 3")]
    [InlineData("""{ "entities": [] }""", "no entities")]
    public void Broken_sources_are_rejected_with_a_message_that_names_the_problem(string json, string expected)
    {
        var error = Assert.Throws<InvalidDataException>(() => Cook(json));
        Assert.Contains(expected, error.Message);
    }
}
