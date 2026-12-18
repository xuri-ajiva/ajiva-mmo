using System.Numerics;
using Client.Renderer.Shadows;
using Xunit;

namespace Client.Renderer.Tests;

public sealed class ShadowCascadesTests
{
    private static readonly Vector3 Sun = Vector3.Normalize(new Vector3(-0.5f, -1f, -0.3f));
    private static readonly Matrix4x4 Projection =
        Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3, 16f / 9, 0.01f, 1000f);

    private static Matrix4x4 View(Vector3 position, float yaw) =>
        Matrix4x4.CreateLookAt(position, position + new Vector3(MathF.Cos(yaw), -0.2f, MathF.Sin(yaw)), Vector3.UnitY);

    [Fact]
    public void Splits_grow_and_end_at_the_shadow_distance()
    {
        var settings = new SunShadows(MaxDistance: 80);
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];

        var count = ShadowCascades.Compute(View(Vector3.Zero, 0.3f), Projection, Sun, settings, cascades);

        Assert.Equal(4, count);
        for (var i = 1; i < count; i++)
        {
            Assert.True(cascades[i].SplitFar > cascades[i - 1].SplitFar);
            Assert.True(cascades[i].TexelWorldSize > cascades[i - 1].TexelWorldSize);
        }

        Assert.Equal(80f, cascades[count - 1].SplitFar, 0.001f);
    }

    [Theory]
    [InlineData(0f, 0.3f)]
    [InlineData(1f, 2.5f)]
    [InlineData(0.5f, -1.2f)]
    public void Each_cascade_holds_its_slice_of_the_view_frustum(float lambda, float yaw)
    {
        var view = View(new Vector3(3, 2, -7), yaw);
        Assert.True(Matrix4x4.Invert(view, out var inverseView));
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        var count = ShadowCascades.Compute(view, Projection, Sun, new SunShadows(SplitLambda: lambda), cascades);

        var near = ShadowCascades.SplitNear;
        for (var i = 0; i < count; i++)
        {
            foreach (var depth in (ReadOnlySpan<float>)[near, cascades[i].SplitFar])
            foreach (var (sx, sy) in (ReadOnlySpan<(float, float)>)[(-1, -1), (-1, 1), (1, -1), (1, 1)])
            {
                var viewCorner = new Vector3(sx * depth / Projection.M11, sy * depth / Projection.M22, -depth);
                var clip = Vector4.Transform(Vector3.Transform(viewCorner, inverseView), cascades[i].ViewProjection);
                Assert.InRange(clip.X / clip.W, -1f, 1f);
                Assert.InRange(clip.Y / clip.W, -1f, 1f);
                Assert.InRange(clip.Z / clip.W, -1e-4f, 1f + 1e-4f);
            }

            near = cascades[i].SplitFar;
        }
    }

    [Fact]
    public void Moving_the_camera_moves_the_maps_by_whole_texels()
    {
        const uint mapSize = 1024;
        var settings = new SunShadows(MapSize: mapSize);
        Span<ShadowCascade> before = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        Span<ShadowCascade> after = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        var count = ShadowCascades.Compute(View(new Vector3(1, 2, 3), 0.7f), Projection, Sun, settings, before);
        ShadowCascades.Compute(View(new Vector3(1.013f, 2.004f, 2.991f), 0.7f), Projection, Sun, settings, after);

        var point = new Vector3(4, 0, 9);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(before[i].TexelWorldSize, after[i].TexelWorldSize, 1e-6f);
            var shift = Texel(before[i]) - Texel(after[i]);
            Assert.Equal(MathF.Round(shift.X), shift.X, 0.01f);
            Assert.Equal(MathF.Round(shift.Y), shift.Y, 0.01f);
        }

        Vector2 Texel(ShadowCascade cascade)
        {
            var clip = Vector4.Transform(point, cascade.ViewProjection);
            return new Vector2(clip.X, clip.Y) * (mapSize * 0.5f);
        }
    }

    [Fact]
    public void Turning_the_camera_keeps_the_cascade_sizes()
    {
        Span<ShadowCascade> a = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        Span<ShadowCascade> b = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        var count = ShadowCascades.Compute(View(Vector3.Zero, 0f), Projection, Sun, new SunShadows(), a);
        ShadowCascades.Compute(View(Vector3.Zero, 2f), Projection, Sun, new SunShadows(), b);

        for (var i = 0; i < count; i++) Assert.Equal(a[i].TexelWorldSize, b[i].TexelWorldSize, 1e-6f);
    }
}
