using System.Numerics;
using Xunit;

namespace Tidepool.Tests;

public sealed class CourseTests
{
    private static readonly Vector2 Start = new(5000, 5000), East = Vector2.UnitX, South = Vector2.UnitY;

    private readonly Course _course = new(TerrainMap.Open());

    public CourseTests()
    {
        _course.Start(100, Start);
        Assert.True(_course.Steered(100, 0, Start, Craft.Foot));
    }

    [Fact]
    public void A_direction_shows_at_once_and_counts_when_the_server_has_it()
    {
        var number = _course.Steer(East * 3, since: 101);
        Assert.Equal(Start, _course.Expected(101));
        Assert.Equal(Start + East * 2.5f, _course.Expected(101.5));
        Assert.Equal(Start + East * 10, _course.Expected(103));
        Assert.Equal(Start, _course.At);

        // The server heard of it two ticks later than hoped.
        Assert.True(_course.Steered(103, number, Start, Craft.Foot));
        Assert.False(_course.IsWaiting);
        Assert.Equal(Start + East * 5, _course.Expected(104));
        _course.MoveTo(106);
        Assert.Equal(Start + East * 15, _course.At);
    }

    [Fact]
    public void Directions_that_the_server_has_yet_to_hear_of_stay()
    {
        var first = _course.Steer(East, since: 100);
        var second = _course.Steer(South, since: 102);
        Assert.Equal(Start + East * 10 + South * 5, _course.Expected(103));
        Assert.True(_course.Steered(101, first, Start, Craft.Foot));
        Assert.True(_course.IsWaiting);
        Assert.Equal(Start + East * 5 + South * 5, _course.Expected(103));
        Assert.True(_course.Steered(104, second, Start + East * 15, Craft.Foot));
        Assert.Equal(South, _course.Direction);
    }

    [Fact]
    public void Being_somewhere_else_is_noticed_and_taken_over()
    {
        Assert.True(_course.Steered(100, _course.Steer(East, since: 100), Start, Craft.Foot));
        var elsewhere = Start + new Vector2(1, 7);
        // Another craft, still the same direction.
        Assert.False(_course.Steered(103, _course.Number, elsewhere, Craft.Skiff));
        Assert.Equal((elsewhere, East, Craft.Skiff), (_course.At, _course.Direction, _course.Craft));
    }
}
