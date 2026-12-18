using System.Numerics;
using Client.Renderer.Culling;
using Xunit;

namespace Client.Renderer.Tests;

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
