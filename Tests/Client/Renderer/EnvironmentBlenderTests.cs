using Engine.Client.Renderer;
using System.Numerics;
using Engine.Common.Core.Assets;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class EnvironmentBlenderTests
{
    [Fact]
    public void BoxWeight_is_zero_outside_smooth_at_edge_and_one_inside_core()
    {
        var center = Vector3.Zero;
        var size = new Vector3(10, 10, 10); // half-size = 5
        const float blend = 2f;

        Assert.Equal(0f, EnvironmentBlender.BoxWeight(new Vector3(6, 0, 0), center, Quaternion.Identity, size, blend));
        Assert.Equal(0f, EnvironmentBlender.BoxWeight(new Vector3(5, 0, 0), center, Quaternion.Identity, size, blend));
        Assert.Equal(0.5f, EnvironmentBlender.BoxWeight(new Vector3(4, 0, 0), center, Quaternion.Identity, size, blend), 4);
        Assert.Equal(1f, EnvironmentBlender.BoxWeight(new Vector3(3, 0, 0), center, Quaternion.Identity, size, blend));
        Assert.Equal(1f, EnvironmentBlender.BoxWeight(Vector3.Zero, center, Quaternion.Identity, size, blend));
    }

    [Fact]
    public void BoxWeight_respects_zone_rotation()
    {
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f); // 90 deg Y swaps X and Z
        var size = new Vector3(20, 4, 4); // long along local X -> world Z after 90 deg rotation

        Assert.Equal(1f, EnvironmentBlender.BoxWeight(new Vector3(0, 0, 8), Vector3.Zero, rot, size, 0f));
        Assert.Equal(0f, EnvironmentBlender.BoxWeight(new Vector3(8, 0, 0), Vector3.Zero, rot, size, 0f));
    }

    [Fact]
    public void Higher_priority_zone_overrides_lower_priority_and_blends_smoothly()
    {
        var baseEnv = new LevelEnvironment(
            Fog: new LevelFog(Enabled: true, Density: 0.02f, SkyStrength: 1.0f),
            ColorGrading: new LevelColorGrading(Exposure: 1.5f, Contrast: 1.2f));

        LevelZone[] zones =
        [
            new("OuterHall", Vector3.Zero, Quaternion.Identity, new Vector3(40, 10, 40), BlendDistance: 0f, Priority: 1,
                new LevelEnvironment(Fog: new LevelFog(Density: 0.06f, SkyStrength: 0.2f))),
            new("InnerSanctum", Vector3.Zero, Quaternion.Identity, new Vector3(10, 10, 10), BlendDistance: 2f, Priority: 2,
                new LevelEnvironment(
                    Fog: new LevelFog(Density: 0.20f, SkyStrength: 0.0f),
                    ColorGrading: new LevelColorGrading(Exposure: 2.0f, Contrast: 1.4f, Saturation: 1.2f, BlackPoint: 0.1f),
                    CameraLook: new LevelCameraLook(Vignette: 0.4f))),
        ];

        // Outside both zones -> base environment
        var outside = EnvironmentBlender.Evaluate(baseEnv, zones, new Vector3(30, 0, 0));
        Assert.Equal(0.02f, outside.Fog.Density, 4);
        Assert.Equal(1.0f, outside.Fog.SkyStrength, 4);
        Assert.Equal(1.5f, outside.ColorGrading.Exposure, 4);

        // Inside outer hall only
        var inHall = EnvironmentBlender.Evaluate(baseEnv, zones, new Vector3(10, 0, 0));
        Assert.Equal(0.06f, inHall.Fog.Density, 4);
        Assert.Equal(0.2f, inHall.Fog.SkyStrength, 4);
        Assert.Equal(1.5f, inHall.ColorGrading.Exposure, 4);

        // Halfway across inner sanctum blend edge (x = 4 -> margin 1 of blend 2 -> w = 0.5)
        var edge = EnvironmentBlender.Evaluate(baseEnv, zones, new Vector3(4, 0, 0));
        Assert.Equal(0.13f, edge.Fog.Density, 4);
        Assert.Equal(0.1f, edge.Fog.SkyStrength, 4);
        Assert.Equal(1.75f, edge.ColorGrading.Exposure, 4);
        Assert.Equal((0.05f, 0.2f, 0f), (edge.ColorGrading.BlackPoint, edge.CameraLook.Vignette, edge.CameraLook.Grain));
        Assert.Equal((1.3f, 1.1f), (edge.ColorGrading.Contrast, edge.ColorGrading.Saturation), (a, b) => MathF.Abs(a.Item1 - b.Item1) + MathF.Abs(a.Item2 - b.Item2) < 1e-4f);

        // Deep inside inner sanctum -> priority 2 wins
        var inside = EnvironmentBlender.Evaluate(baseEnv, zones, Vector3.Zero);
        Assert.Equal(0.20f, inside.Fog.Density, 4);
        Assert.Equal(0.0f, inside.Fog.SkyStrength, 4);
        Assert.Equal(2.0f, inside.ColorGrading.Exposure, 4);
    }

    [Fact]
    public void Weather_of_a_zone_blends_in()
    {
        var level = new LevelEnvironment(Fog: new LevelFog(Enabled: true, Patchiness: 0.2f, Wind: new Vector3(2, 0, 0)), Rain: new LevelRain(0.2f));
        LevelZone[] zones =
        [
            new("Bank", Vector3.Zero, Quaternion.Identity, new Vector3(10), BlendDistance: 2f, Priority: 1, new LevelEnvironment(
                Sky: new LevelSky(Overcast: 1f), Fog: new LevelFog(Patchiness: 0.8f, Wind: new Vector3(0, 0, 4)),
                Reflections: new LevelReflections(Enabled: true), Rain: new LevelRain(0.8f),
                DepthOfField: new LevelDepthOfField(Enabled: true, Aperture: 0.24f, Blur: LevelDefocusBlur.Discs))),
        ];

        var outside = EnvironmentBlender.Evaluate(level, zones, new Vector3(20, 0, 0));
        Assert.Equal((0f, 0.2f, new Vector3(2, 0, 0), false),
            (outside.SkyLight.Overcast, outside.Fog.Patchiness, outside.Fog.Wind, outside.Reflections.Enabled));

        var halfway = EnvironmentBlender.Evaluate(level, zones, new Vector3(4, 0, 0));
        Assert.Equal(0.5f, halfway.SkyLight.Overcast, 1e-4f);
        Assert.Equal(0.5f, halfway.Fog.Patchiness, 1e-4f);
        Assert.Equal((0.2f, 0.5f), (outside.Rain.Strength, MathF.Round(halfway.Rain.Strength, 4)));
        Assert.Equal(0f, Vector3.Distance(new Vector3(1, 0, 2), halfway.Fog.Wind), 1e-4f);
        Assert.True(EnvironmentBlender.Evaluate(level, zones, Vector3.Zero).Reflections.Enabled);
        Assert.Equal(new DepthOfField(), outside.DepthOfField);
        Assert.Equal(0.12f, halfway.DepthOfField.Aperture, 1e-4f);
        Assert.Equal(new DepthOfField(Enabled: true, Aperture: 0.24f, Blur: DefocusBlur.Discs), EnvironmentBlender.Evaluate(level, zones, Vector3.Zero).DepthOfField);
    }
}
