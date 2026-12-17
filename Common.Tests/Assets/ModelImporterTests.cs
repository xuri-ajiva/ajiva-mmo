using System.Numerics;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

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
}
