using System.Numerics;
using Common.Assets;
using Xunit;

namespace Client.Renderer.Tests;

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
            ColorGrading: new LevelColorGrading(Exposure: 1.5f));

        LevelZone[] zones =
        [
            new("OuterHall", Vector3.Zero, Quaternion.Identity, new Vector3(40, 10, 40), BlendDistance: 0f, Priority: 1,
                new LevelEnvironment(Fog: new LevelFog(Density: 0.06f, SkyStrength: 0.2f))),
            new("InnerSanctum", Vector3.Zero, Quaternion.Identity, new Vector3(10, 10, 10), BlendDistance: 2f, Priority: 2,
                new LevelEnvironment(
                    Fog: new LevelFog(Density: 0.20f, SkyStrength: 0.0f),
                    ColorGrading: new LevelColorGrading(Exposure: 2.0f))),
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

        // Deep inside inner sanctum -> priority 2 wins
        var inside = EnvironmentBlender.Evaluate(baseEnv, zones, Vector3.Zero);
        Assert.Equal(0.20f, inside.Fog.Density, 4);
        Assert.Equal(0.0f, inside.Fog.SkyStrength, 4);
        Assert.Equal(2.0f, inside.ColorGrading.Exposure, 4);
    }
}
