using System.Numerics;
using System.Text.Json.Nodes;
using Engine.Common.Core.Assets;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class MaterialCookerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ajiva-material-" + Guid.NewGuid().ToString("N"), "GameData");

    public MaterialCookerTests()
    {
        Write("Props/box.obj", """
            mtllib box.mtl
            o Box
            v 0 0 0
            v 1 0 0
            v 1 1 0
            vn 0 0 1
            usemtl Red
            f 1//1 2//1 3//1
            """);
        Write("Props/box.mtl", "newmtl Red\nKd 1 0 0\n");
        Write("Materials/wet.material.json", """
            {
              // Rain
              "base": "../Props/box.obj#material/Red",
              "roughness": 0.1
            }
            """);
        Write("Materials/gold.material.json", """{ "base": "wet.material.json", "metallic": 1, "alphaMode": "mask" }""");
    }

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);

    [Fact]
    public void A_material_file_changes_only_what_it_names_of_its_base()
    {
        var (session, models) = Session();
        var gold = models.CookMaterial("gold.material.json", Path.Combine(_root, "Materials"));

        Assert.Equal(AssetId.FromKey("gamedata/materials/gold/material"), gold);
        var data = Read(session, gold);
        Assert.Equal(new Vector4(1, 0, 0, 1), data.BaseColorFactor);
        Assert.Equal((0.1f, 1f, AlphaMode.Mask), (data.RoughnessFactor, data.MetallicFactor, data.AlphaMode));
    }

    [Fact]
    public void A_level_node_uses_material_files_for_its_mesh_and_for_parts_of_its_model()
    {
        Write("Levels/test.level.json", """
            {
              "assets": { "box": "../Props/box.obj" },
              "nodes": [
                { "name": "Mesh", "mesh": "@box#mesh/Box", "material": "../Materials/wet.material.json" },
                { "name": "Model", "model": "@box", "materials": { "Red": "../Materials/gold.material.json" } }
              ]
            }
            """);
        var (session, models) = Session();
        var level = new LevelCooker(session, new Dictionary<AssetId, AssetType>(), models).Cook(Path.Combine(_root, "Levels/test.level.json"), "test");

        var render = MemoryPackSerializer.Deserialize<LevelRenderData>(Blob(session, level, AssetChannels.Render))!;
        Assert.Equal([AssetId.FromKey("gamedata/materials/wet/material"), AssetId.FromKey("gamedata/materials/gold/material")],
            render.Geometry.Instances.Select(instance => instance.Material));
    }

    [Fact]
    public void Each_texture_can_use_the_second_uv_set()
    {
        AssetId a = AssetId.FromKey("a"), b = AssetId.FromKey("b");
        var from = MaterialCooker.Plain with { NormalTexture = new TextureRef(a, 1), OcclusionTexture = a };
        var source = JsonNode.Parse("""{ "emissiveTexture": "b.png", "emissiveTexCoord": 1, "occlusionTexCoord": 1, "baseColorTexCoord": 1 }""")!;
        var material = MaterialCooker.Apply(source.AsObject(), from, (_, _) => b);
        Assert.Equal((new TextureRef(b, 1), new TextureRef(a, 1), new TextureRef(a, 1)),
            (material.EmissiveTexture, material.NormalTexture, material.OcclusionTexture));
        Assert.True(material.BaseColorTexture.IsEmpty);
        Assert.Throws<InvalidDataException>(() => MaterialCooker.Apply(JsonNode.Parse("""{ "normalTexCoord": 2 }""")!.AsObject(), from, (_, _) => b));
    }

    [Fact]
    public void A_pattern_comes_from_the_base_unless_the_file_names_one()
    {
        MaterialData Apply(string source, MaterialData from) => MaterialCooker.Apply(JsonNode.Parse(source)!.AsObject(), from, (_, _) => default);

        var floor = Apply("""{ "pattern": "Mandelbrot", "patternScale": 0.0005 }""", MaterialCooker.Plain);
        Assert.Equal((SurfacePattern.Mandelbrot, 0.0005f), (floor.Pattern, floor.PatternScale));
        Assert.Equal(floor, Apply("{}", floor));
        var road = Apply("""{ "pattern": "Asphalt", "wetness": 0.7, "retroreflection": 0.2 }""", MaterialCooker.Plain);
        Assert.Equal((SurfacePattern.Asphalt, 1f, 0.7f, 0.2f), (road.Pattern, road.PatternScale, road.Wetness, road.Retroreflection));
        Assert.Equal(SurfacePattern.None, Apply("""{ "pattern": "None" }""", floor).Pattern);
    }

    [Fact]
    public void Layers_come_from_the_base_unless_the_file_names_them()
    {
        MaterialData Apply(string source, MaterialData from) => MaterialCooker.Apply(JsonNode.Parse(source)!.AsObject(), from, (_, _) => default);

        Assert.False(MaterialCooker.Plain.HasLayers);
        var foil = Apply("""{ "clearcoat": 0.5, "iridescence": 1, "filmThickness": 300 }""", MaterialCooker.Plain);
        Assert.Equal((true, 0.5f, 1f, 300f), (foil.HasLayers, foil.Clearcoat, foil.Iridescence, foil.FilmThickness));
        var stocking = Apply("""{ "clearcoat": 0, "iridescence": 0, "knit": 0.7, "underColor": [0.6, 0.4, 0.3], "sheen": [0.1, 0.2, 0.3] }""", foil);
        Assert.Equal((0f, 0f, 300f, 0.7f), (stocking.Clearcoat, stocking.Iridescence, stocking.FilmThickness, stocking.Knit));
        Assert.Equal((new Vector3(0.6f, 0.4f, 0.3f), new Vector3(0.1f, 0.2f, 0.3f)), (stocking.UnderColor, stocking.Sheen));
    }

    [Theory]
    [InlineData("""{ "clearcoat": 1.5 }""", "clearcoat")]
    [InlineData("""{ "sheen": [1, 1] }""", "sheen")]
    [InlineData("""{ "pattern": "Mandelbrod" }""", "pattern")]
    [InlineData("""{ "pattern": "Mandelbrot", "patternScale": 0 }""", "patternScale")]
    [InlineData("""{ "wetness": 1.5 }""", "wetness")]
    [InlineData("""{ "retroreflection": -1 }""", "retroreflection")]
    [InlineData("""{ "base": "loop.material.json" }""", "its own base")]
    [InlineData("""{ "base": "missing.material.json" }""", "does not exist")]
    [InlineData("""{ "base": "../Props/box.obj" }""", "neither")]
    [InlineData("""{ "roughnes": 1 }""", "roughnes")]
    [InlineData("""{ "baseColor": [1, 1] }""", "3 or 4")]
    [InlineData("""{ "normalTexture": "missing.png" }""", "missing.png")]
    public void A_mistake_is_named(string source, string expected)
    {
        Write("Materials/loop.material.json", source);
        var (_, models) = Session();
        var error = Assert.Throws<InvalidDataException>(() => models.CookMaterial("loop.material.json", Path.Combine(_root, "Materials")));
        Assert.Contains(expected, error.Message);
    }

    private void Write(string file, string text)
    {
        var path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private (CookSession Session, ModelSources Models) Session()
    {
        var session = new CookSession(new MemoryBlobStore());
        var layout = new VertexLayout(12, [new("Position", VertexElementFormat.Float32x3, 0)]);
        return (session, new ModelSources(session, new SourceFiles(_root), null, new ModelCookOptions("", layout), NullLogger.Instance));
    }

    private static MaterialData Read(CookSession session, AssetId id) =>
        MemoryPackSerializer.Deserialize<MaterialData>(Blob(session, id, AssetChannels.Render))!;

    private static u8[] Blob(CookSession session, AssetId id, AssetChannels channel)
    {
        var blob = session.Entries.Single(entry => entry.Id == id).Blobs.First(blob => (blob.Channel & channel) != 0);
        var bytes = BlobContent.Read(session.Store, blob);
        return bytes;
    }
}
