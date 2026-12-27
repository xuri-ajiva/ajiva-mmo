using System.Numerics;
using Engine.Client.Renderer.Shadows;
using Xunit;

namespace Tests.Client.Renderer;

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
    public void The_angle_to_a_face_is_that_to_the_nearest_direction_it_shows()
    {
        const int steps = 60;
        var random = new Random(5);
        for (var i = 0; i < 40; i++)
        {
            var direction = Vector3.Normalize(new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) - new Vector3(0.5f));
            for (var face = 0; face < CubeFaces.Count; face++)
            {
                var matrix = CubeFaces.ViewProjection(face, Vector3.Zero, Near, Far);
                var right = new Vector3(matrix.M11, matrix.M21, matrix.M31);
                var up = new Vector3(matrix.M12, matrix.M22, matrix.M32);
                var forward = new Vector3(matrix.M14, matrix.M24, matrix.M34);
                var nearest = MathF.PI;
                for (var x = -steps; x <= steps; x++)
                    for (var y = -steps; y <= steps; y++)
                    {
                        var shown = Vector3.Normalize(forward + right * x / steps + up * y / steps);
                        nearest = MathF.Min(nearest, MathF.Acos(Math.Clamp(Vector3.Dot(shown, direction), -1, 1)));
                    }

                var angle = CubeFaces.AngleTo(face, direction);
                Assert.True(angle <= nearest + 1e-3f && angle >= nearest - 0.02f, $"{direction} to face {face}: {angle}, not {nearest}");
            }
        }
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
