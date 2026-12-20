using System.Numerics;
using Client.Renderer.PbrRenderer;
using Common.Assets;
using Xunit;

namespace Client.Renderer.Tests;

public sealed class SceneLightsTests
{
    [Fact]
    public void Level_lights_replace_demo_lights_and_respect_castShadows()
    {
        var lights = new SceneLights();
        Assert.True(lights.PointCount > 0); // Demo lights by default.

        lights.SetLevelLights(
        [
            new LevelLight("Hero", LevelLightKind.Point, new Vector3(1, 2, 3), -Vector3.UnitZ,
                new Vector3(1, 0.5f, 0.25f), 4f, 12f, CastShadows: true),
            new LevelLight("Fill", LevelLightKind.Point, new Vector3(-4, 2, 0), -Vector3.UnitZ,
                new Vector3(0.2f, 0.6f, 1f), 2f, 10f, CastShadows: false),
        ], useDemoLights: false);

        Assert.Equal(2, lights.PointCount);
        Assert.Equal(1, lights.Points.Length); // Only the shadow-casting light enters the shadow pool.
        Assert.Equal(new Vector3(1, 2, 3), lights.Points[0].Position);
    }

    [Fact]
    public void Empty_authored_level_lights_have_zero_points_while_demo_mode_keeps_demo_lights()
    {
        var lights = new SceneLights();
        lights.SetLevelLights([], useDemoLights: false);
        Assert.Equal(0, lights.PointCount);
        Assert.Equal(0, lights.Points.Length);

        lights.SetLevelLights([], useDemoLights: true);
        Assert.True(lights.PointCount > 0);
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
        ], useDemoLights: false);

        var start = lights.Points[0];
        Assert.True(start.Moves);
        Assert.True(Vector3.Distance(new Vector3(0, 2, 3), start.Position) < 1e-4f);

        lights.Animate(MathF.PI * 0.5f);
        var moved = lights.Points[0];
        Assert.True(Vector3.Distance(new Vector3(3, 2.5f, 0), moved.Position) < 1e-4f, $"Got {moved.Position}");
    }
}
