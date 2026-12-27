using Engine.Client.Renderer;
using System.Numerics;
using Engine.Client.Renderer.Detail;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Shadows;
using Xunit;

namespace Tests.Client.Renderer.Detail;

public class DetailViewTests
{
    private static readonly Matrix4x4 Projection = Matrix4x4.CreatePerspectiveFieldOfView(1, 16 / 9f, 0.1f, 100);

    [Fact]
    public void What_is_nearer_looks_larger_down_to_the_nearest_point_of_its_box()
    {
        var camera = Camera(pixelError: 1);

        Assert.Equal(100 / 5f, camera.Sight(new Vector3(-1, -1, 5), new Vector3(1, 1, 8)).Mesh, 3);
        Assert.Equal(100 / 10f, camera.Sight(new Vector3(-1, -1, 10), new Vector3(1, 1, 30)).Mesh, 3);
        // From inside there is an end to it.
        Assert.Equal(1000, camera.Sight(new Vector3(-1), new Vector3(1)).Mesh, 3);
    }

    [Fact]
    public void Textures_count_for_more_in_the_picture_and_shapes_for_less_with_a_larger_limit()
    {
        var camera = Camera(pixelError: 4);

        // The view looks along -Z.
        var behind = camera.Sight(new Vector3(-1, -1, 5), new Vector3(1, 1, 8));
        var ahead = camera.Sight(new Vector3(-1, -1, -8), new Vector3(1, 1, -5));

        Assert.Equal((5f, 5f), (behind.Mesh, ahead.Mesh));
        Assert.Equal(20f, behind.Texture, 3);
        var corner = Vector3.Normalize(new Vector3(1 / Projection.M11, 1 / Projection.M22, 1)).Z;
        Assert.Equal(20f / (corner * corner), ahead.Texture, 3);
    }

    [Fact]
    public void A_cube_map_sees_as_far_as_its_light_reaches()
    {
        var lamp = DetailView.Cube(new Vector3(10, 0, 0), 5, 256, 2);

        Assert.Equal(default, lamp.Sight(new Vector3(0, -1, -1), new Vector3(4, 1, 1)));
        var (mesh, texture) = lamp.Sight(new Vector3(0, -1, -1), new Vector3(6, 1, 1));
        Assert.Equal(128 / 4f / 2, mesh, 3);
        Assert.Equal(128 / 4f, texture, 3);
    }

    [Fact]
    public void A_sun_cascade_sees_the_same_everywhere_in_its_box()
    {
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[1];
        Span<bool> placed = stackalloc bool[1];
        ShadowCascades.Update(Matrix4x4.Identity, Projection, new Vector3(0, -1, 0), new SunShadows(CascadeCount: 1, MaxDistance: 20),
            cascades, placed);
        var sun = DetailView.Sun(cascades[0], 1);

        var expected = 1 / cascades[0].TexelWorldSize;
        Assert.Equal(expected, sun.Sight(new Vector3(1), new Vector3(2)).Mesh, 3);
        Assert.Equal(expected, sun.Sight(new Vector3(-9), new Vector3(-8)).Mesh, 3);
        Assert.Equal(default, sun.Sight(new Vector3(500, 0, 0), new Vector3(501, 1, 1)));
    }

    private static DetailView Camera(float pixelError) =>
        DetailView.Camera(new CameraView(Vector3.Zero, Matrix4x4.Identity, Projection), 100, pixelError);
}
