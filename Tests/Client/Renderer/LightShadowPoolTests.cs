using System.Numerics;
using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.Shadows;
using Xunit;

namespace Tests.Client.Renderer;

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
    public void A_new_light_stays_dark_until_its_map_is_drawn_and_comes_on_with_its_whole_shadow()
    {
        var pool = new LightShadowPool(Few with { FacesPerFrame = 6 });
        ShadowLight[] lights = [At(1, 5), At(2, 20)];
        Step(pool, lights);
        Assert.Equal((0, 0), (pool.Brightness(1), pool.Brightness(2)));
        Assert.Equal(1, pool.Waiting);

        Step(pool, lights);
        Assert.True(pool.TryGet(1, out var shadow));
        Assert.Equal(1, shadow.Strength);
        Assert.InRange(pool.Brightness(1), 0.01f, 0.99f);
        Assert.Equal(0, pool.Brightness(2));

        Step(pool, lights, frames: 10);
        Assert.Equal((1, 1), (pool.Brightness(1), pool.Brightness(2)));
        Assert.Equal(0, pool.Waiting);
    }

    [Fact]
    public void A_light_that_shone_without_a_map_goes_on_shining_while_its_shadow_fades_in()
    {
        var pool = new LightShadowPool(Few);
        Step(pool, [At(1, 200)], frames: 3);
        Assert.False(pool.TryGet(1, out _));
        Assert.Equal(1, pool.Brightness(1));

        var strength = 0f;
        for (var frame = 0; frame < 10; frame++)
        {
            Step(pool, [At(1, 5)]);
            Assert.Equal(1, pool.Brightness(1));
            Assert.True(pool.TryGet(1, out var shadow));
            Assert.InRange(shadow.Strength - strength, 0, 0.2f);
            strength = shadow.Strength;
        }

        Assert.Equal(1, strength);
    }

    [Fact]
    public void A_light_that_waits_in_vain_comes_on_without_a_shadow()
    {
        var pool = new LightShadowPool(Few with { FacesPerFrame = 6 });
        ShadowLight[] lights = [At(1, 5), At(2, 20)];
        Step(pool, lights);

        lights[1] = At(2, 200); // Now too small for a map.
        Step(pool, lights);
        Assert.InRange(pool.Brightness(2), 0.01f, 0.99f);
        Step(pool, lights, frames: 10);

        Assert.False(pool.TryGet(2, out _));
        Assert.Equal(1, pool.Brightness(2));
    }

    [Fact]
    public void A_light_that_gave_up_its_map_stays_on_whenever_it_is_to_have_one_again()
    {
        for (var frames = 1; frames < 20; frames++)
        {
            var pool = new LightShadowPool(Few with { FacesPerFrame = 6 });
            ShadowLight[] lights = [At(1, 5), At(2, 20)];
            Step(pool, lights);
            // Now too small for a map, and others take all of them.
            lights = [At(1, 5), At(2, 200), .. Enumerable.Range(3, 6).Select(i => At((ulong)i, 5 + i))];
            Step(pool, lights, frames: frames);
            var before = pool.Brightness(2);

            lights[1] = At(2, 3);
            Step(pool, lights);

            Assert.True(pool.Brightness(2) >= before, $"After {frames} frames it went from {before} to {pool.Brightness(2)}.");
        }
    }

    [Theory]
    [InlineData(1, 1, 0, 0)]
    [InlineData(16, 1, 4, 11)]
    [InlineData(168, 8, 32, 128)]
    public void Settings_for_a_number_of_lights_have_that_many_maps(int lights, int large, int medium, int small) =>
        Assert.Equal([large, medium, small], LightShadowSettings.For(lights).Classes.Select(c => c.Count));

    [Fact]
    public void Only_lights_that_moved_or_whose_casters_did_are_drawn_again()
    {
        var pool = new LightShadowPool(Few);
        Step(pool, [At(1, 5), At(2, 6), At(3, 30)], frames: 5);

        pool.Invalidate([new Vector4(0, 3, -30, 1.5f), new Vector4(0, 3, -5, 0.9f)]); // Reaches into the third, misses the first.
        Step(pool, [At(1, 5), At(2, 6.1f), At(3, 30)]);

        Assert.Equal([2ul, 3ul], pool.Draws.ToArray().Select(draw => draw.Light.Id));

        pool.Invalidate(new Vector3(-1, 2, -31), new Vector3(1, 3, -29)); // Around the third.
        Step(pool, [At(1, 5), At(2, 6.1f), At(3, 30)]);
        Assert.Equal([3ul], pool.Draws.ToArray().Select(draw => draw.Light.Id));

        pool.Invalidate(1);
        pool.Invalidate(99);
        Step(pool, [At(1, 5), At(2, 6.1f), At(3, 30)]);
        Assert.Equal([1ul], pool.Draws.ToArray().Select(draw => draw.Light.Id));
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

        // Two spare maps are left, so the third new light has to wait for one.
        ShadowLight[] after = [..before, At(100, 0), At(101, 0.1f), At(102, 0.2f)];
        var strength = 1f;
        var frames = 0;
        for (; !after[6..].All(light => pool.TryGet(light.Id, out _)) && frames < 30; frames++)
        {
            Step(pool, after, back);
            var lowest = before.Min(light => pool.TryGet(light.Id, out var shadow) ? shadow.Strength : 0);
            Assert.InRange(strength - lowest, 0, 0.2f);
            strength = lowest;
        }

        Assert.InRange(frames, 5, 12);
        // One had to make room for a large map and one for a small one, though any of them could have gone.
        Step(pool, after, back, frames: 30);
        Assert.Equal(4, before.Count(light => pool.TryGet(light.Id, out _)));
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

    [Theory]
    [InlineData(0)]
    [InlineData(0.1f)]
    public void Without_movement_every_choice_of_maps_comes_to_rest(float fadeSeconds)
    {
        for (var seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            var pool = new LightShadowPool(new LightShadowSettings() with { FadeSeconds = fadeSeconds });
            var lights = Enumerable.Range(0, 220).Select(i => new ShadowLight((ulong)i,
                new Vector3(random.NextSingle() * 96 - 48, random.NextSingle() * 5, random.NextSingle() * 96 - 48), i % 10 == 0 ? 10 : 6)).ToArray();
            Step(pool, lights, new Vector3(4, 2, 4), new Vector3(0.5f, 0, -0.8f), frames: 100);

            Step(pool, lights, new Vector3(4, 2, 4), new Vector3(0.5f, 0, -0.8f));

            Assert.True(pool.Draws.IsEmpty, $"Seed {seed} still draws {pool.Draws.Length} maps.");
            Assert.Equal(0, pool.Waiting);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_light_that_shines_in_view_never_gets_darker(int seed)
    {
        // Far more lights than maps, many of them moving, so lights win and lose maps all the time.
        var pool = new LightShadowPool(Few);
        var random = new Random(seed);
        var lights = Enumerable.Range(0, 80).Select(i => new ShadowLight((ulong)i,
            new Vector3(random.NextSingle() * 40 - 20, 0, -random.NextSingle() * 40), 3)).ToArray();
        var before = new float[lights.Length];
        for (var frame = 0; frame < 3000; frame++)
        {
            for (var i = 0; i < lights.Length; i += 2)
                lights[i] = lights[i] with { Position = lights[i].Position + new Vector3(MathF.Sin(frame * 0.05f + i), 0, MathF.Cos(frame * 0.05f + i)) * 0.3f };
            var position = new Vector3(0, 0, 10 + 5 * MathF.Sin(frame * 0.03f));
            var view = LookingAlong(position, -Vector3.UnitZ);
            pool.Update(lights, view, position, PixelsPerRadian, Frame);
            foreach (var light in lights)
            {
                var visible = view.Intersects(light.Position - new Vector3(light.Radius), light.Position + new Vector3(light.Radius));
                var brightness = pool.Brightness(light.Id);
                if (visible) Assert.True(brightness >= before[light.Id], $"Light {light.Id} went from {before[light.Id]} to {brightness} in frame {frame}.");
                before[light.Id] = visible ? brightness : 0;
            }
        }
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(4, 0, false)]
    [InlineData(4, 0, true)]
    [InlineData(4, 1.5f, true)]
    public void Shadows_in_view_do_not_come_and_go_while_the_camera_strafes(float speed, float turn, bool moving)
    {
        var settings = new LightShadowSettings();
        var pool = new LightShadowPool(settings);
        var random = new Random(1);
        var rest = Enumerable.Range(0, 1000).Select(i => new ShadowLight((ulong)i,
            new Vector3(random.NextSingle() * 96 - 48, 1 + random.NextSingle() * 4, random.NextSingle() * 96 - 48), 6, moving && i % 8 == 0)).ToArray();
        var lights = rest.ToArray();
        // Per light: its shadow in the last frame, which way that changed last, and when it last turned around.
        var before = new (float Strength, bool Visible, int Direction, float TurnedAt)[lights.Length];
        Array.Fill(before, (0, false, 0, -100));
        for (var frame = 0; frame < 60 * 30; frame++)
        {
            var time = frame * Frame;
            foreach (ref var light in lights.AsSpan())
                if (light.Moves) light = light with { Position = rest[light.Id].Position + new Vector3(MathF.Cos(time + light.Id), 0, MathF.Sin(time + light.Id)) };
            var position = new Vector3(speed / 1.5f * MathF.Sin(time * 1.5f), 1.8f, 10);
            var (sin, cos) = MathF.SinCos(turn * 0.5f * MathF.Sin(time * 1.1f));
            var view = LookingAlong(position, new Vector3(sin, 0, -cos));
            pool.Update(lights, view, position, PixelsPerRadian, Frame);
            AssertMapsAreNotShared(pool, lights);

            foreach (var light in lights)
            {
                ref var last = ref before[light.Id];
                var visible = view.Intersects(light.Position - new Vector3(light.Radius), light.Position + new Vector3(light.Radius));
                var strength = pool.TryGet(light.Id, out var shadow) ? shadow.Strength : 0;
                var direction = visible && last.Visible ? Math.Sign(strength - last.Strength) : 0;
                if (direction != 0 && direction != last.Direction)
                {
                    if (last.Direction != 0) Assert.True(time - last.TurnedAt > settings.HoldSeconds - 2 * Frame, $"Light {light.Id} turned around after {time - last.TurnedAt} s.");
                    (last.Direction, last.TurnedAt) = (direction, time);
                }

                (last.Strength, last.Visible) = (strength, visible);
                if (!visible) last.Direction = 0;
            }
        }
    }

    [Fact]
    public void Of_lights_that_look_the_same_the_moving_ones_get_the_shadows()
    {
        var pool = new LightShadowPool(Few);
        var lights = Enumerable.Range(0, 12).Select(i => At((ulong)i, 10 + i * 0.1f) with { Moves = i >= 6 }).ToArray();
        Step(pool, lights, frames: 20);
        Assert.All(lights, light => Assert.Equal(light.Moves, pool.TryGet(light.Id, out _)));
    }

    private static void AssertMapsAreNotShared(LightShadowPool pool, ShadowLight[] lights)
    {
        var taken = new HashSet<ShadowMapSlot>();
        foreach (var light in lights)
            if (pool.TryGet(light.Id, out var shadow)) Assert.True(taken.Add(shadow.Slot), "Two lights use one map.");
    }
}
