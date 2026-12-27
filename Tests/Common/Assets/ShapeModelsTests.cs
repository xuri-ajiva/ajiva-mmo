using System.Numerics;
using Engine.Common.Core.Assets;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets.Cooking;
using Engine.Server.Core.Assets.Cooking.Shapes;
using Xunit;

namespace Tests.Common.Assets;

public sealed class ShapeModelsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-shape-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("\"tube\": { \"points\": [[0,0,0], [0,2,0], [1,3,0]], \"radii\": [0.2] }")]
    [InlineData("\"lathe\": { \"profile\": [[0.3,0], [0.2,1], [0,1.2]], \"at\": [1,0,0] }")]
    [InlineData("\"box\": { \"size\": [1,2,3], \"rotation\": [10,20,30] }")]
    [InlineData("\"plate\": { \"outline\": [[0,0], [1,0], [1,0.5], [0,1]], \"depth\": 0.1, \"rotation\": [10,20,30] }")]
    [InlineData("\"tree\": { \"height\": 5, \"radius\": 0.1, \"branches\": 6, \"leaves\": 0.5 }")]
    [InlineData("\"tree\": { \"height\": 5, \"radius\": 0.1, \"branches\": 9, \"needles\": 0.1 }")]
    [InlineData("\"fallenLeaves\": {}")]
    [InlineData("\"road\": { \"length\": 40, \"reach\": 20 }")]
    public void The_front_of_every_triangle_is_where_its_normals_point(string shape)
    {
        var model = Read($"{{ \"parts\": [ {{ \"name\": \"Part\", {shape} }} ] }}");

        Assert.NotEmpty(model.Meshes);
        foreach (var mesh in model.Meshes)
        {
            Assert.NotEmpty(mesh.Indices);
            var wrong = 0;
            for (var i = 0; i < mesh.Indices.Length; i += 3)
            {
                var (a, b, c) = (mesh.Indices[i], mesh.Indices[i + 1], mesh.Indices[i + 2]);
                var front = Vector3.Cross(mesh.Positions[b] - mesh.Positions[a], mesh.Positions[c] - mesh.Positions[a]);
                // Where a bar bends, its inside folds a little.
                if (Vector3.Dot(front, mesh.Normals![a] + mesh.Normals[b] + mesh.Normals[c]) < -1e-7f) wrong++;
            }

            Assert.True(wrong <= mesh.Indices.Length / 3 / 50, $"{wrong} of {mesh.Indices.Length / 3} triangles of {mesh.Name} face backwards.");
        }
    }

    [Fact]
    public void A_seed_makes_the_same_tree()
    {
        const string tree = "\"parts\": [ { \"name\": \"Oak\", \"tree\": { \"height\": 5, \"branches\": 5 } } ]";
        var (first, again, other) = (Read($"{{ \"seed\": 1, {tree} }}"), Read($"{{ \"seed\": 1, {tree} }}"), Read($"{{ \"seed\": 2, {tree} }}"));

        Assert.Equal(first.Meshes[0].Positions, again.Meshes[0].Positions);
        Assert.NotEqual(first.Meshes[0].Positions, other.Meshes[0].Positions);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "parts": [ { "name": "Nothing" } ] }""")]
    [InlineData("""{ "parts": [ { "name": "Clockwise", "plate": { "outline": [[0,0], [0,1], [1,0]] } } ] }""")]
    [InlineData("""{ "parts": [ { "name": "Arrow", "plate": { "outline": [[0,0], [1,0], [0.2,0.2], [0,1]] } } ] }""")]
    [InlineData("""{ "parts": [ { "name": "Pole", "tube": { "points": [[0,0,0]], "radii": [1] } } ] }""")]
    [InlineData("""{ "parts": [ { "name": "Pole", "tube": { "points": [[0,0], [0,1]], "radii": [1] } } ] }""")]
    [InlineData("""{ "parts": [ { "name": "Pole", "cube": {} } ] }""")]
    [InlineData("""
        { "parts": [ { "name": "A", "material": "x.material.json", "box": { "size": [1,1,1] } },
                     { "name": "A", "material": "y.material.json", "box": { "size": [1,1,1] } } ] }
        """)]
    public void A_mistake_names_the_file(string json) =>
        Assert.Contains("test.shape.json", Assert.Throws<InvalidDataException>(() => Read(json)).Message);

    [Fact]
    public void Its_parts_have_the_materials_it_names()
    {
        File.WriteAllText(Path.Combine(_folder, "iron.material.json"), """{ "baseColor": [0.1, 0.2, 0.3, 1], "metallic": 1 }""");
        var path = Write("""{ "parts": [ { "name": "Pole", "material": "iron.material.json", "box": { "size": [1, 2, 1] } } ] }""");
        var session = new CookSession(new MemoryBlobStore());
        var layout = new VertexLayout(12, [new VertexElement("Position", VertexElementFormat.Float32x3, 0)]);

        var cooked = new ModelSources(session, new SourceFiles(_folder), null, new ModelCookOptions("", layout), NullLogger.Instance).CookModel(path);

        var instance = Assert.Single(cooked.Scene.Instances);
        var blob = session.Entries.Single(entry => entry.Id == instance.Material).Blobs.Single();
        var material = MemoryPackSerializer.Deserialize<MaterialData>(BlobContent.Read(session.Store, blob))!;
        Assert.Equal((0.2f, 1f), (material.BaseColorFactor.Y, material.MetallicFactor));

        // By itself, a model can't find out what a material file is.
        Assert.Throws<InvalidDataException>(() => new ModelCooker(new CookSession(new MemoryBlobStore()), new SourceFiles(_folder), null, NullLogger.Instance)
            .Cook(path, new ModelCookOptions("test", layout)));
    }

    private ImportedModel Read(string json) => ShapeModels.Read(Write(json));

    private string Write(string json)
    {
        var path = Path.Combine(_folder, "test.shape.json");
        File.WriteAllText(path, json);
        return path;
    }
}
