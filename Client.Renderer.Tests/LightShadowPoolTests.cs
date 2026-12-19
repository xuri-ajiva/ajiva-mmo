using System.Numerics;
using Client.Renderer.Culling;
using Client.Renderer.Shadows;
using Xunit;

namespace Client.Renderer.Tests;

public sealed class LightShadowPoolTests
{
    private const float Frame = 1 / 60f;
    private const float PixelsPerRadian = 1000;
    private static readonly LightShadowSettings Few = new([new(512, 2), new(128, 4)], FacesPerFrame: 12, FadeSeconds: 0.1f);

    private static Frustum LookingAlong(Vector3 position, Vector3 direction) => new(
        Matrix4x4.CreateLookAt(position, position + direction, Vector3.UnitY) *
        Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2, 1, 0.1f, 1000));

    private static void Step(LightShadowPool pool, ReadOnlySpan<ShadowLight> lights, Vector3 position = default,
        Vector3? direction = null, int frames = 1)
    {
        for (var i = 0; i < frames; i++)
            pool.Update(lights, LookingAlong(position, direction ?? -Vector3.UnitZ), position, PixelsPerRadian, Frame);
    }

    private static ShadowLight At(ulong id, float distance, float radius = 2) => new(id, new Vector3(0, 0, -distance), radius);

    [Fact]
    public void Entering_a_place_with_ten_thousand_lights_stays_within_the_budget_and_settles()
    {
        var settings = new LightShadowSettings();
        var pool = new LightShadowPool(settings);
        var random = new Random(1);
        var lights = Enumerable.Range(0, 10_000).Select(i => new ShadowLight((ulong)i,
            new Vector3(random.NextSingle() * 200 - 100, random.NextSingle() * 10 - 5, -random.NextSingle() * 200), 5)).ToArray();

        var drawn = new HashSet<ulong>();
        for (var frame = 0; frame < 200; frame++)
        {
            Step(pool, lights);
            Assert.InRange(pool.Draws.Length * 6, 0, settings.FacesPerFrame);
            foreach (var draw in pool.Draws) Assert.True(drawn.Add(draw.Light.Id), "A light that didn't change was drawn again.");
            AssertMapsAreNotShared(pool, lights);
        }

        Assert.Equal(settings.Classes.Sum(c => c.Count), drawn.Count);
        Assert.Equal(0, pool.Draws.Length);
    }

    [Fact]
    public void The_lights_that_look_largest_are_drawn_first()
    {
        var pool = new LightShadowPool(Few);

        Step(pool, [At(1, 60), At(2, 5), At(3, 20), At(4, 3)]);

        Assert.Equal([4ul, 2ul], pool.Draws.ToArray().Select(draw => draw.Light.Id));
    }

    [Fact]
    public void Shadows_fade_in_after_their_map_is_drawn()
    {
        var pool = new LightShadowPool(Few);
        Step(pool, [At(1, 5)]);
        Assert.True(pool.TryGet(1, out var first));
        Assert.Equal(0, first.Strength);

        Step(pool, [At(1, 5)]);
        Assert.True(pool.TryGet(1, out var second));
        Assert.InRange(second.Strength, 0.01f, 0.99f);

        Step(pool, [At(1, 5)], frames: 10);
        Assert.True(pool.TryGet(1, out var last));
        Assert.Equal(1, last.Strength);
    }

    [Fact]
    public void Only_lights_that_moved_or_whose_casters_did_are_drawn_again()
    {
        var pool = new LightShadowPool(Few);
        Step(pool, [At(1, 5), At(2, 6), At(3, 30)], frames: 5);

        Step(pool, [At(1, 5), At(2, 6.1f), At(3, 30) with { CasterVersion = 1 }]);

        Assert.Equal([2ul, 3ul], pool.Draws.ToArray().Select(draw => draw.Light.Id));
    }

    [Fact]
    public void Too_many_moving_lights_take_turns_and_keep_the_position_their_map_was_drawn_from()
    {
        var pool = new LightShadowPool(Few); // Two maps per frame for six lights.
        var lastDrawn = new Dictionary<ulong, int>();
        for (var frame = 0; frame < 120; frame++)
        {
            var lights = Enumerable.Range(0, 6).Select(i => At((ulong)i, 4 + i * 3 + frame * 0.01f)).ToArray();
            Step(pool, lights);
            foreach (var draw in pool.Draws) lastDrawn[draw.Light.Id] = frame;
            if (frame < 20) continue;
            foreach (var light in lights)
            {
                Assert.InRange(frame - lastDrawn[light.Id], 0, 12);
                Assert.True(pool.TryGet(light.Id, out var shadow));
                Assert.Equal(4 + (int)light.Id * 3 + lastDrawn[light.Id] * 0.01f, -shadow.DrawnFor.Position.Z, 1e-4f);
            }
        }
    }

    [Fact]
    public void A_light_that_comes_closer_gets_a_larger_map_without_its_shadow_going_away()
    {
        var pool = new LightShadowPool(Few);
        Step(pool, [At(1, 40)], frames: 20);
        Assert.True(pool.TryGet(1, out var far));
        Assert.Equal((1, 1f), (far.Slot.Class, far.Strength));

        Step(pool, [At(1, 3)]);

        Assert.True(pool.TryGet(1, out var near));
        Assert.Equal((0, 1f), (near.Slot.Class, near.Strength));
    }

    [Fact]
    public void Looking_away_and_back_draws_nothing_again()
    {
        var pool = new LightShadowPool(Few);
        ShadowLight[] lights = [At(1, 5), At(2, 30)];
        Step(pool, lights, frames: 20);
        Step(pool, lights, direction: Vector3.UnitZ, frames: 50);

        Step(pool, lights);

        Assert.Equal(0, pool.Draws.Length);
        Assert.True(pool.TryGet(1, out var shadow));
        Assert.Equal(1, shadow.Strength);
    }

    [Fact]
    public void A_visible_light_fades_out_before_a_more_important_one_takes_its_map()
    {
        var pool = new LightShadowPool(Few);
        var before = Enumerable.Range(0, 6).Select(i => At((ulong)i, 70 + i)).ToArray();
        Step(pool, before, frames: 30);
        // From further back they are too small for a map, but keep theirs while nobody asks.
        var back = new Vector3(0, 0, 40);
        Step(pool, before, back, frames: 30);
        Assert.All(before, light => Assert.True(pool.TryGet(light.Id, out _)));

        ShadowLight[] after = [..before, At(100, 0)];
        var strength = 1f;
        var frames = 0;
        for (; !pool.TryGet(100, out _) && frames < 30; frames++)
        {
            Step(pool, after, back);
            var lowest = before.Min(light => pool.TryGet(light.Id, out var shadow) ? shadow.Strength : 0);
            Assert.InRange(strength - lowest, 0, 0.2f);
            strength = lowest;
        }

        Assert.InRange(frames, 5, 12);
        // Only one light had to go, though any of them could have.
        Step(pool, after, back, frames: 30);
        Assert.Equal(5, before.Count(light => pool.TryGet(light.Id, out _)));
        AssertMapsAreNotShared(pool, after);
    }

    [Fact]
    public void Wandering_through_moving_and_vanishing_lights_never_shares_a_map_or_leaks_one()
    {
        var pool = new LightShadowPool(Few);
        var random = new Random(7);
        var lights = Enumerable.Range(0, 60).Select(i => new ShadowLight((ulong)i,
            new Vector3(random.NextSingle() * 60 - 30, 0, random.NextSingle() * 60 - 30), 3)).ToArray();
        for (var frame = 0; frame < 2000; frame++)
        {
            var (sin, cos) = MathF.SinCos(frame * 0.02f);
            if (frame % 50 == 0) lights = [..lights.Skip(1), lights[0] with { Id = lights[0].Id + 1000 }];
            ref var moving = ref lights[frame % lights.Length];
            moving = moving with { Position = moving.Position + new Vector3(0.5f, 0, 0) };
            Step(pool, lights, new Vector3(sin * 20, 0, cos * 20), new Vector3(cos, 0, sin));
            Assert.InRange(pool.Draws.Length, 0, 2);
            AssertMapsAreNotShared(pool, lights);
        }

        // Every map still goes to somebody once the camera rests.
        var close = Enumerable.Range(0, 6).Select(i => At(5000 + (ulong)i, 4 + i)).ToArray();
        Step(pool, close, frames: 60);
        Assert.All(close, light => Assert.True(pool.TryGet(light.Id, out _)));
    }

    private static void AssertMapsAreNotShared(LightShadowPool pool, ShadowLight[] lights)
    {
        var taken = new HashSet<ShadowMapSlot>();
        foreach (var light in lights)
            if (pool.TryGet(light.Id, out var shadow)) Assert.True(taken.Add(shadow.Slot), "Two lights use one map.");
    }
}
