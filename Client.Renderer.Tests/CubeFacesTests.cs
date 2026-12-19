using System.Numerics;
using Client.Renderer.Shadows;
using Xunit;

namespace Client.Renderer.Tests;

public sealed class CubeFacesTests
{
    private const float Near = 0.05f, Far = 10;
    private static readonly Vector3 Light = new(3, -2, 5);

    /// <summary>Where the texture unit looks for a direction, from the cube map table of the WebGPU specification.</summary>
    [Theory]
    [InlineData(0, 4, 1, 2, -2, -1)]
    [InlineData(1, -4, 1, 2, 2, -1)]
    [InlineData(2, 1, 4, 2, 1, 2)]
    [InlineData(3, 1, -4, 2, 1, -2)]
    [InlineData(4, 1, 2, 4, 1, -2)]
    [InlineData(5, 1, 2, -4, -1, -2)]
    public void A_point_is_drawn_where_the_cube_map_is_read_for_it(int face, float x, float y, float z, float s, float t)
    {
        var clip = Vector4.Transform(new Vector4(Light + new Vector3(x, y, z), 1), CubeFaces.ViewProjection(face, Light, Near, Far));

        Assert.Equal(4, clip.W, 1e-5f);
        Assert.Equal((s / 4 + 1) / 2, (clip.X / clip.W + 1) / 2, 1e-5f);
        Assert.Equal((t / 4 + 1) / 2, (1 - clip.Y / clip.W) / 2, 1e-5f);
        // What PointShadow in the lit shaders compares with.
        Assert.Equal(Near * (Far / 4 - 1) / (Far - Near), clip.Z / clip.W, 1e-5f);
    }

    [Fact]
    public void Depth_runs_from_one_at_the_near_plane_to_zero_at_the_reach()
    {
        for (var face = 0; face < CubeFaces.Count; face++)
        {
            var matrix = CubeFaces.ViewProjection(face, Vector3.Zero, Near, Far);
            var forward = new Vector3(matrix.M14, matrix.M24, matrix.M34);
            Assert.Equal(1, DepthAt(matrix, forward * Near), 1e-4f);
            Assert.Equal(0, DepthAt(matrix, forward * Far), 1e-4f);
        }

        static float DepthAt(Matrix4x4 matrix, Vector3 point)
        {
            var clip = Vector4.Transform(new Vector4(point, 1), matrix);
            return clip.Z / clip.W;
        }
    }
}
