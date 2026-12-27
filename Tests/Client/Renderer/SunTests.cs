using Engine.Client.Renderer;
using System.Numerics;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class SunTests
{
    [Fact]
    public void The_default_time_keeps_the_light_the_shot_histories_were_made_with()
    {
        var sun = new Sun();

        Assert.Equal(0f, Vector3.Distance(Vector3.Normalize(new Vector3(0.5f, 1f, 0.3f)), sun.ToSun), 1e-3f);
        Assert.Equal(0f, Vector3.Distance(new Vector3(2f, 1.9f, 1.8f), sun.Color), 1e-2f);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(130f)]
    public void It_rises_where_it_is_told_and_sets_on_the_other_side(float heading)
    {
        var (sin, cos) = MathF.SinCos(float.DegreesToRadians(heading));
        var east = new Vector3(cos, 0, sin);

        Assert.Equal(0f, Vector3.Distance(east, new Sun(Sun.Sunrise, heading).ToSun), 1e-5f);
        Assert.Equal(0f, Vector3.Distance(-east, new Sun(Sun.Sunset, heading).ToSun), 1e-5f);
    }

    [Fact]
    public void Low_sunlight_is_weaker_and_redder_and_there_is_none_at_night()
    {
        var (noon, evening) = (new Sun(12).Color, new Sun(17.5f).Color);

        Assert.True(evening.X < noon.X);
        Assert.True(evening.Z / evening.X < noon.Z / noon.X * 0.5f);
        Assert.Equal(Vector3.Zero, new Sun(19).Color);
        Assert.Equal(Vector3.Zero, new Sun(5).Color);
    }

    [Theory]
    [InlineData(10f, 1.5f, 11.5f)]
    [InlineData(17.5f, 1f, 6.5f)]
    [InlineData(17.5f, 25f, 6.5f)]
    [InlineData(6.5f, -1f, 17.5f)]
    public void Running_time_skips_the_night(float time, float hours, float expected)
    {
        var later = new Sun(time, 40).After(hours);

        Assert.Equal(expected, later.TimeOfDay, 1e-3f);
        Assert.Equal(40, later.SunriseHeading);
    }
}
