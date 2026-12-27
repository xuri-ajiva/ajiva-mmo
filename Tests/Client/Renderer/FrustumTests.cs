using System.Numerics;
using Engine.Client.Renderer.Culling;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class FrustumTests
{
    // At the origin looking down -z, 90° vertical field of view, square, near 0.1, far 100.
    private static readonly Frustum View = new(
        Matrix4x4.CreateLookAt(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY) *
        Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2, 1, 0.1f, 100f));

    private static bool Sees(Vector3 centre, float half) =>
        View.Intersects(centre - new Vector3(half), centre + new Vector3(half));

    [Fact]
    public void Boxes_in_front_are_kept() => Assert.True(Sees(new Vector3(0, 0, -10), 1));

    [Theory]
    [InlineData(0, 0, -1)]
    [InlineData(0, 1, 0)]
    [InlineData(0.6f, -0.8f, 0)]
    public void The_pyramid_around_a_cone_holds_the_cone_and_not_much_else(float x, float y, float z)
    {
        var direction = new Vector3(x, y, z);
        var position = new Vector3(3, 1, -2);
        var side = Vector3.Normalize(Vector3.Cross(direction, new Vector3(0.3f, 0.5f, 0.8f)));
        var cone = Frustum.Cone(position, direction, angle: 0.5f, near: 0.1f, far: 50);

        for (var turn = 0f; turn < MathF.Tau; turn += 0.3f)
        {
            var around = Vector3.Transform(side, Quaternion.CreateFromAxisAngle(direction, turn));
            Assert.True(Shows(0.49f), $"{turn}");
            Assert.False(Shows(0.8f), $"{turn}");

            bool Shows(float angle)
            {
                var point = position + (direction * MathF.Cos(angle) + around * MathF.Sin(angle)) * 20;
                return cone.Intersects(point, point);
            }
        }

        Assert.False(cone.Intersects(position - direction * 3, position - direction * 2));
    }

    [Fact]
    public void Boxes_behind_are_culled() => Assert.False(Sees(new Vector3(0, 0, 10), 1));

    [Fact]
    public void Boxes_beyond_the_far_plane_are_culled() => Assert.False(Sees(new Vector3(0, 0, -200), 1));

    [Theory]
    [InlineData(-30, 0)]
    [InlineData(30, 0)]
    [InlineData(0, -30)]
    [InlineData(0, 30)]
    public void Boxes_beside_the_view_are_culled(float x, float y) => Assert.False(Sees(new Vector3(x, y, -10), 1));

    [Fact]
    public void Boxes_crossing_a_side_plane_are_kept() => Assert.True(Sees(new Vector3(10.5f, 0, -10), 1));

    [Fact]
    public void A_box_around_the_camera_is_kept() => Assert.True(Sees(Vector3.Zero, 5));
}
