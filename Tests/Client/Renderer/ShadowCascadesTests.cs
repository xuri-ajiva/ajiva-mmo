using Engine.Client.Renderer;
using System.Numerics;
using Engine.Client.Renderer.Shadows;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class ShadowCascadesTests
{
    private static readonly Vector3 Sun = Vector3.Normalize(new Vector3(-0.5f, -1f, -0.3f));
    private static readonly Matrix4x4 Projection =
        Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3, 16f / 9, 0.01f, 1000f);

    private static Matrix4x4 View(Vector3 position, float yaw) =>
        Matrix4x4.CreateLookAt(position, position + new Vector3(MathF.Cos(yaw), -0.2f, MathF.Sin(yaw)), Vector3.UnitY);

    private static int Compute(Matrix4x4 view, Matrix4x4 projection, Vector3 light, SunShadows settings,
        Span<ShadowCascade> cascades)
    {
        Span<bool> placed = stackalloc bool[ShadowCascades.MaxCount];
        return ShadowCascades.Update(view, projection, light, settings, cascades, placed);
    }

    [Fact]
    public void Splits_grow_and_end_at_the_shadow_distance()
    {
        var settings = new SunShadows(MaxDistance: 80);
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];

        var count = Compute(View(Vector3.Zero, 0.3f), Projection, Sun, settings, cascades);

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
        var count = Compute(view, Projection, Sun, new SunShadows(SplitLambda: lambda), cascades);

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
        var count = Compute(View(new Vector3(1, 2, 3), 0.7f), Projection, Sun, settings, before);
        Compute(View(new Vector3(1.013f, 2.004f, 2.991f), 0.7f), Projection, Sun, settings, after);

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
    public void Boxes_cast_into_a_cascade_only_where_they_overlap_it()
    {
        var view = View(Vector3.Zero, 0f);
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        Compute(view, Projection, Sun, new SunShadows(), cascades);
        var near = cascades[0];
        // In front of the camera, inside the first slice.
        var ahead = new Vector3(2, -0.4f, 0);
        var half = new Vector3(0.2f);

        Assert.True(ShadowCascades.Overlaps(near, ahead - half, ahead + half));
        // Far to the side of the first cascade.
        Assert.False(ShadowCascades.Overlaps(near, ahead - half + new Vector3(0, 0, 50), ahead + half + new Vector3(0, 0, 50)));
        // Straight up toward the sun, far outside the cascade's depth range: still a caster.
        var towardSun = ahead - Sun * 200;
        Assert.True(ShadowCascades.Overlaps(near, towardSun - half, towardSun + half));
        // Straight down away from the sun, beyond the far end: can't shadow anything in it.
        var belowAll = ahead + Sun * 200;
        Assert.False(ShadowCascades.Overlaps(near, belowAll - half, belowAll + half));
    }

    [Fact]
    public void Cascades_stay_put_for_small_moves_and_still_hold_the_view()
    {
        var settings = new SunShadows();
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        Span<bool> placed = stackalloc bool[ShadowCascades.MaxCount];
        var count = ShadowCascades.Update(View(new Vector3(1, 2, 3), 0.7f), Projection, Sun, settings, cascades, placed);
        for (var i = 0; i < count; i++) Assert.True(placed[i]);
        var first = cascades.ToArray();

        // A few centimetres: well inside every cascade's margin.
        var moved = View(new Vector3(1.05f, 2, 3.04f), 0.7f);
        ShadowCascades.Update(moved, Projection, Sun, settings, cascades, placed);

        for (var i = 0; i < count; i++)
        {
            Assert.False(placed[i]);
            Assert.Equal(first[i].ViewProjection, cascades[i].ViewProjection);
        }

        AssertHoldsSlices(moved, cascades[..count]);
    }

    [Fact]
    public void Cascades_move_once_the_camera_leaves_their_margin()
    {
        var settings = new SunShadows(MaxRedrawsPerFrame: ShadowCascades.MaxCount);
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        Span<bool> placed = stackalloc bool[ShadowCascades.MaxCount];
        var count = ShadowCascades.Update(View(Vector3.Zero, 0.7f), Projection, Sun, settings, cascades, placed);

        var far = View(new Vector3(30, 0, -20), 0.7f);
        ShadowCascades.Update(far, Projection, Sun, settings, cascades, placed);

        for (var i = 0; i < count; i++) Assert.True(placed[i]);
        AssertHoldsSlices(far, cascades[..count]);
    }

    [Fact]
    public void Redraw_cap_limits_cached_updates_per_frame_and_eventually_updates_all()
    {
        var settings = new SunShadows(MaxRedrawsPerFrame: 1);
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        Span<bool> placed = stackalloc bool[ShadowCascades.MaxCount];
        Span<uint> stale = stackalloc uint[ShadowCascades.MaxCount];
        var count = ShadowCascades.Update(View(Vector3.Zero, 0.7f), Projection, Sun, settings, cascades, placed,
            staleFrames: stale);
        // Uninitialized cascades all place on frame 0.
        for (var i = 0; i < count; i++) Assert.True(placed[i]);

        var far = View(new Vector3(30, 0, -20), 0.7f);
        for (var frame = 0; frame < count; frame++)
        {
            ShadowCascades.Update(far, Projection, Sun, settings, cascades, placed, staleFrames: stale);
            for (var i = 0; i < count; i++) Assert.Equal(i == frame, placed[i]);
        }

        AssertHoldsSlices(far, cascades[..count]);
    }

    [Fact]
    public void Outdated_cascades_are_drawn_again_in_turns()
    {
        var settings = new SunShadows(MaxRedrawsPerFrame: 1);
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        Span<bool> placed = stackalloc bool[ShadowCascades.MaxCount];
        Span<uint> stale = stackalloc uint[ShadowCascades.MaxCount];
        Span<bool> outdated = [false, true, false, true];
        var view = View(Vector3.Zero, 0.7f);
        ShadowCascades.Update(view, Projection, Sun, settings, cascades, placed, staleFrames: stale);

        List<int> drawn = [];
        for (var frame = 0; frame < 4; frame++)
        {
            ShadowCascades.Update(view, Projection, Sun, settings, cascades, placed, outdated: outdated, staleFrames: stale);
            for (var i = 0; i < placed.Length; i++)
            {
                if (!placed[i]) continue;
                drawn.Add(i);
                outdated[i] = false;
            }
        }

        Assert.Equal([1, 3], drawn);
        Assert.Equal(0, stale.IndexOfAnyExcept(0u) + 1);
    }

    [Fact]
    public void Redraw_cap_rotates_through_all_cascades_when_sun_moves_every_frame()
    {
        var settings = new SunShadows(MaxRedrawsPerFrame: 1);
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        Span<bool> placed = stackalloc bool[ShadowCascades.MaxCount];
        Span<uint> stale = stackalloc uint[ShadowCascades.MaxCount];
        var view = View(Vector3.Zero, 0.7f);
        var count = ShadowCascades.Update(view, Projection, Sun, settings, cascades, placed, staleFrames: stale);

        var redrawn = new bool[count];
        for (var frame = 0; frame < count; frame++)
        {
            var sun = Vector3.Normalize(Sun + new Vector3((frame + 1) * 0.02f, 0, 0));
            ShadowCascades.Update(view, Projection, sun, settings, cascades, placed, staleFrames: stale);
            Assert.Equal(1, placed[..count].ToArray().Count(p => p));
            for (var i = 0; i < count; i++) redrawn[i] |= placed[i];
        }

        Assert.All(redrawn, Assert.True);
    }

    private static void AssertHoldsSlices(Matrix4x4 view, ReadOnlySpan<ShadowCascade> cascades)
    {
        Assert.True(Matrix4x4.Invert(view, out var inverseView));
        var near = ShadowCascades.SplitNear;
        foreach (var cascade in cascades)
        {
            foreach (var depth in (ReadOnlySpan<float>)[near, cascade.SplitFar])
            foreach (var (sx, sy) in (ReadOnlySpan<(float, float)>)[(-1, -1), (-1, 1), (1, -1), (1, 1)])
            {
                var viewCorner = new Vector3(sx * depth / Projection.M11, sy * depth / Projection.M22, -depth);
                var clip = Vector4.Transform(Vector3.Transform(viewCorner, inverseView), cascade.ViewProjection);
                Assert.InRange(clip.X, -1f, 1f);
                Assert.InRange(clip.Y, -1f, 1f);
                Assert.InRange(clip.Z, -1e-4f, 1f + 1e-4f);
            }

            near = cascade.SplitFar;
        }
    }

    [Fact]
    public void Casters_up_to_the_reach_keep_their_distance_in_the_map()
    {
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        var count = Compute(View(Vector3.Zero, 0f), Projection, Sun, new SunShadows(), cascades);
        var receiver = new Vector3(2, -0.4f, 0);
        var caster = receiver - Sun * ShadowCascades.CasterReach;

        foreach (var cascade in cascades[..count])
        {
            var (low, high) = (Vector3.Transform(receiver, cascade.ViewProjection).Z,
                Vector3.Transform(caster, cascade.ViewProjection).Z);
            Assert.InRange(high, 0f, 1f);
            Assert.Equal(ShadowCascades.CasterReach, (low - high) * cascade.DepthRange, 0.01f);
        }
    }

    [Fact]
    public void Turning_the_camera_moves_no_cascade()
    {
        var settings = new SunShadows();
        Span<ShadowCascade> cascades = stackalloc ShadowCascade[ShadowCascades.MaxCount];
        Span<bool> placed = stackalloc bool[ShadowCascades.MaxCount];
        var position = new Vector3(40, 3, -25);
        var count = ShadowCascades.Update(View(position, 0f), Projection, Sun, settings, cascades, placed);

        for (var yaw = 0.1f; yaw < 2 * MathF.PI; yaw += 0.1f)
        {
            var turned = View(position, yaw);
            ShadowCascades.Update(turned, Projection, Sun, settings, cascades, placed);

            Assert.DoesNotContain(true, placed[..count].ToArray());
            AssertHoldsSlices(turned, cascades[..count]);
        }
    }
}
