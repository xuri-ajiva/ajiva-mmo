using System.Numerics;
using Engine.Client.Renderer.PbrRenderer;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class ReversedProjectionTests
{
    private const float FieldOfView = MathF.PI / 3;
    private const float Aspect = 16f / 9;
    private const float Near = 0.01f;
    private const float Far = 100000f;

    [Fact]
    public void Near_maps_to_one_and_far_to_zero()
    {
        var projection = ReversedProjection.CreatePerspectiveFieldOfView(FieldOfView, Aspect, Near, Far);

        Assert.True(MathF.Abs(DepthAt(projection, -Near) - 1f) < 1e-6f);
        Assert.True(MathF.Abs(DepthAt(projection, -Far)) < 1e-6f);
    }

    [Fact]
    public void Matches_the_standard_projection_except_for_depth()
    {
        var standard = Matrix4x4.CreatePerspectiveFieldOfView(FieldOfView, Aspect, Near, Far);
        var reversed = ReversedProjection.CreatePerspectiveFieldOfView(FieldOfView, Aspect, Near, Far);

        Assert.Equal(standard.M11, reversed.M11);
        Assert.Equal(standard.M22, reversed.M22);
        Assert.Equal(standard.M31, reversed.M31);
        Assert.Equal(standard.M32, reversed.M32);
        Assert.Equal(standard.M34, reversed.M34);
        Assert.Equal(standard.M41, reversed.M41);
        Assert.Equal(standard.M42, reversed.M42);
        Assert.Equal(standard.M44, reversed.M44);
    }

    [Fact]
    public void Distant_points_a_metre_apart_get_different_depths()
    {
        var projection = ReversedProjection.CreatePerspectiveFieldOfView(FieldOfView, Aspect, Near, Far);

        var nearer = DepthAt(projection, -5000f);
        var farther = DepthAt(projection, -5001f);

        Assert.True(nearer > farther);
    }

    [Fact]
    public void Points_a_centimetre_apart_at_one_kilometre_get_different_depths()
    {
        var projection = ReversedProjection.CreatePerspectiveFieldOfView(FieldOfView, Aspect, Near, Far);

        var nearer = DepthAt(projection, -1000f);
        var farther = DepthAt(projection, -1000.01f);

        Assert.True(nearer > farther);
    }

    private static float DepthAt(Matrix4x4 projection, float viewZ)
    {
        var clip = Vector4.Transform(new Vector4(0, 0, viewZ, 1), projection);
        return clip.Z / clip.W;
    }
}
