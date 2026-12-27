using Engine.Client.Renderer;
using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class SceneLightsTests
{
    [Fact]
    public void Level_lights_respect_castShadows()
    {
        var lights = new SceneLights();
        Assert.Equal(0, lights.PointCount);

        lights.SetLevelLights(
        [
            new LevelLight("Hero", LevelLightKind.Point, new Vector3(1, 2, 3), -Vector3.UnitZ,
                new Vector3(1, 0.5f, 0.25f), 4f, 12f, CastShadows: true),
            new LevelLight("Fill", LevelLightKind.Point, new Vector3(-4, 2, 0), -Vector3.UnitZ,
                new Vector3(0.2f, 0.6f, 1f), 2f, 10f, CastShadows: false),
        ]);

        Assert.Equal(2, lights.PointCount);
        Assert.Equal(1, lights.Points.Length); // Only the shadow-casting light enters the shadow pool.
        Assert.Equal(new Vector3(1, 2, 3), lights.Points[0].Position);
    }

    [Fact]
    public void Orbit_motion_moves_light_over_time_and_marks_it_moving()
    {
        var lights = new SceneLights();
        lights.SetLevelLights(
        [
            new LevelLight("Wisp", LevelLightKind.Point, new Vector3(0, 2, 0), -Vector3.UnitZ,
                Vector3.One, 5f, 10f, CastShadows: true,
                Motion: new LevelLightMotion(LevelLightMotionKind.Orbit, Radius: 3f, Speed: 1f, Phase: 0f, BobAmplitude: 0.5f)),
        ]);

        var start = lights.Points[0];
        Assert.True(start.Moves);
        Assert.True(Vector3.Distance(new Vector3(0, 2, 3), start.Position) < 1e-4f);

        lights.Animate(MathF.PI * 0.5f);
        var moved = lights.Points[0];
        Assert.True(Vector3.Distance(new Vector3(3, 2.5f, 0), moved.Position) < 1e-4f, $"Got {moved.Position}");
    }

    [Fact]
    public void A_light_comes_on_for_who_is_below_it_and_goes_out_again()
    {
        var lights = new SceneLights();
        lights.SetLevelLights(
        [
            new LevelLight("Lantern", LevelLightKind.Point, new Vector3(10, 4, 0), -Vector3.UnitY, Vector3.One, 8f, 12f, CastShadows: true,
                Motion: new LevelLightMotion(LevelLightMotionKind.Approach, Radius: 3f, Speed: 2f)),
        ]);
        var (away, below) = (Vector3.Zero, new Vector3(8, 1.7f, 1));

        Assert.Equal(0, IntensityAfter(0, null));
        Assert.Equal(0, IntensityAfter(1, away));
        Assert.Equal(2, IntensityAfter(0.25f, below), 1e-4f); // Halfway, and eyes see it squared.
        Assert.Equal(8, IntensityAfter(0.25f, below), 1e-4f);
        Assert.Equal(2, IntensityAfter(0.25f, away), 1e-4f);
        Assert.Equal(8, IntensityAfter(0, below)); // Pictures in which no time passes show it on or off.

        float IntensityAfter(float seconds, Vector3? viewer)
        {
            lights.Animate(seconds, viewer: viewer is { } eyes ? (eyes, -Vector3.UnitZ) : null);
            return lights.PointColor(0).X;
        }
    }

    [Fact]
    public void A_warning_lamp_flashes()
    {
        var lights = new SceneLights();
        lights.SetLevelLights([Lamp(new LevelLightMotion(LevelLightMotionKind.Blink, Speed: 2f))]);

        List<float> seen = [];
        for (var i = 0; i < 8; i++, lights.Animate(0.125f)) seen.Add(lights.PointColor(0).X);

        Assert.Equal([1, 1, 0, 0, 1, 1, 0, 0], seen);
    }

    [Fact]
    public void Headlights_go_where_the_viewer_goes_and_turn_level_with_the_ground()
    {
        var lights = new SceneLights();
        lights.SetLevelLights([Lamp(new LevelLightMotion(LevelLightMotionKind.Carried)) with { Position = new Vector3(0.6f, -0.5f, -2) }]);
        Assert.Equal(0, lights.PointCount); // Nobody is there to carry it.

        lights.Animate(0, viewer: (new Vector3(10, 1.5f, 0), Vector3.Normalize(new Vector3(1, -1, 0))));

        var light = Assert.Single(lights.Points.ToArray());
        Assert.True(light.Moves);
        Assert.True(Vector3.Distance(new Vector3(12, 1, 0.6f), light.Position) < 1e-4f, $"Got {light.Position}");
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(20, 1)]
    [InlineData(40, 0)]
    [InlineData(180, 0)]
    public void A_spot_light_ends_at_its_outer_angle(float degrees, float share)
    {
        var cone = SceneLights.Cone(-Vector3.UnitY, innerAngle: 20, outerAngle: 40);
        var (sin, cos) = MathF.SinCos(float.DegreesToRadians(degrees));

        // As ShaderCommon.ConeShare does it, before it squares.
        var toLight = new Vector3(sin, cos, 0);
        Assert.Equal(share, Math.Clamp(1 + cone.W - (cone.X * toLight.X + cone.Y * toLight.Y + cone.Z * toLight.Z), 0, 1), 1e-3f);
    }

    [Theory]
    [InlineData(LevelLightMotionKind.None, true)]
    [InlineData(LevelLightMotionKind.Flicker, true)]
    [InlineData(LevelLightMotionKind.Blink, false)]
    [InlineData(LevelLightMotionKind.Approach, false)]
    [InlineData(LevelLightMotionKind.Carried, false)]
    public void Probes_see_only_lights_that_stay_on(LevelLightMotionKind kind, bool seen)
    {
        var lights = new SceneLights();
        lights.SetLevelLights([Lamp(new LevelLightMotion(kind, Radius: 100, Speed: 0)) with { CastShadows = false, Size = 0.2f, Highlights = 0.25f, ShadowBlur = 0.03f }]);
        lights.Animate(0, viewer: (Vector3.Zero, -Vector3.UnitZ));

        // Unshadowed, so it asks nothing of the shadow maps.
        var data = lights.BuildForProbe(new Sun(), null!, Vector3.Zero, 10);

        Assert.Equal(seen ? 2 : 1, data.Length);
        if (seen) Assert.Equal((0.2f, 0.75f, 0.03f), (data[1].Size, data[1].Dullness, data[1].ShadowBlur));
    }

    [Theory]
    [InlineData(LevelLightKind.Spot, 25)]
    [InlineData(LevelLightKind.Point, 180)]
    public void Shadows_of_a_spot_light_are_drawn_only_where_it_shines(LevelLightKind kind, float angle)
    {
        var lights = new SceneLights();
        lights.SetLevelLights([Lamp(new LevelLightMotion(LevelLightMotionKind.Carried)) with { Kind = kind, OuterAngle = 25 }]);
        lights.Animate(0, viewer: (Vector3.Zero, Vector3.UnitX));

        var light = Assert.Single(lights.Points.ToArray());

        Assert.Equal(angle, light.OuterAngle);
        if (kind == LevelLightKind.Spot) Assert.True(Vector3.Distance(Vector3.UnitX, light.Direction) < 1e-4f, $"Got {light.Direction}");
    }

    [Theory]
    [InlineData(12, 1, 0)]
    [InlineData(12, 0, 1)]
    [InlineData(20, 1, 1)]
    public void A_sun_without_light_is_a_lamp_that_reaches_nothing(float timeOfDay, float strength, int type)
    {
        var sun = new Sun(timeOfDay, Strength: strength);

        var light = Assert.Single(new SceneLights().BuildForProbe(sun, null!, Vector3.Zero, 10).ToArray());

        Assert.Equal((type, 0), ((int)light.Type, light.Radius));
    }

    private static LevelLight Lamp(LevelLightMotion motion) =>
        new("Lamp", LevelLightKind.Point, Vector3.Zero, -Vector3.UnitZ, Vector3.One, 1f, 5f, Motion: motion);

    [Fact]
    public void Sparse_ecs_point_light_components_are_collected_with_rotated_offset_and_shadow_flag()
    {
        var world = new NClientEcsWorld();
        var torch = world.CreateEntity();
        world.Position.Set(torch, new Position(new Vector3(10, 0, 5)));
        world.Rotation.Set(torch, new Rotation(Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f)));
        world.PointLight.Set(torch, new PointLight
        {
            Color = new Vector3(1, 0.5f, 0.2f),
            Intensity = 6f,
            Radius = 9f,
            Offset = new Vector3(0, 1.5f, 1f), // +Z rotated +90 deg around Y -> +X
            CastShadows = true,
        });

        var fill = world.CreateEntity();
        world.Position.Set(fill, new Position(new Vector3(-2, 1, 0)));
        world.PointLight.Set(fill, new PointLight
        {
            Color = Vector3.One,
            Intensity = 2f,
            Radius = 5f,
            CastShadows = false,
        });

        var lights = new SceneLights();
        lights.Animate(0f, world);

        Assert.Equal(2, lights.PointCount);
        Assert.Equal(1, lights.Points.Length);
        var shadowLight = lights.Points[0];
        Assert.True(Vector3.Distance(new Vector3(11, 1.5f, 5), shadowLight.Position) < 1e-4f, $"Got {shadowLight.Position}");
        Assert.True(shadowLight.Moves);
    }
}
