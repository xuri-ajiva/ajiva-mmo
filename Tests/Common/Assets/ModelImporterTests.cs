using System.Numerics;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

/// <summary>Conventions of meshes read through Assimp.</summary>
public sealed class ModelImporterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-model-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Texture_coordinates_start_at_the_top_of_the_image_and_bitangents_point_up_in_it(bool mirrored)
    {
        // An upright image on a quad, optionally mirrored left to right: OBJ has V = 0 at the image's bottom.
        var (left, right) = mirrored ? (1, 0) : (0, 1);
        var path = Path.Combine(_folder, "quad.obj");
        File.WriteAllText(path, $"""
                                v 0 0 0
                                v 1 0 0
                                v 1 1 0
                                v 0 1 0
                                vt {left} 0
                                vt {right} 0
                                vt {right} 0.75
                                vt {left} 0.75
                                vn 0 0 1
                                f 1/1/1 2/2/1 3/3/1 4/4/1
                                """);

        var mesh = Assert.Single(ModelImporter.Import(path).Meshes);

        for (var v = 0; v < mesh.Positions.Length; v++)
        {
            var position = mesh.Positions[v];
            Assert.Equal(new Vector2(mirrored ? 1 - position.X : position.X, 1 - position.Y * 0.75f), mesh.TexCoords0![v]);
            var tangent = mesh.Tangents![v];
            var bitangent = Vector3.Cross(mesh.Normals![v], new Vector3(tangent.X, tangent.Y, tangent.Z)) * tangent.W;
            Assert.True(Vector3.Distance(Vector3.UnitY, bitangent) < 1e-4f, $"The bitangent is {bitangent}.");
        }
    }

    /// <summary>A mesh used alone is where its entity is, and the whole model still looks the same.</summary>
    [Fact]
    public void A_mesh_far_from_its_origin_moves_there_and_its_instance_moves_back()
    {
        var path = Path.Combine(_folder, "hall.obj");
        File.WriteAllText(path, """
                                o Far
                                v 100 50 10
                                v 102 50 10
                                v 102 54 10
                                f 1 2 3
                                o Foot
                                v 0 0.01 0
                                v 2 0.01 0
                                v 0 4 0
                                f 4 5 6
                                """);

        var model = ModelImporter.Import(path, 0.5f);

        var far = model.Meshes[0].Positions;
        Assert.Contains(new Vector3(-1, -2, 0), far);
        var placed = far.Select(position => Vector3.Transform(position, model.Instances.Single(instance => instance.Mesh == 0).Transform));
        Assert.Contains(new Vector3(50, 25, 5), placed);
        Assert.Contains(new Vector3(0, 0.01f, 0), model.Meshes[1].Positions);
    }
}
