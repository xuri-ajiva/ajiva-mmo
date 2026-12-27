using System.Numerics;
using Engine.Client.Core.Game;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>When servers hear of the player.</summary>
public sealed class PlayerReportsTests
{
    private readonly PlayerReports _reports = new();

    [Theory]
    [InlineData(60)]
    [InlineData(1000)]
    public void Servers_know_where_somebody_walks_at_any_frame_rate(int framesPerSecond)
    {
        var (position, heard, sent) = (Vector3.Zero, Vector3.Zero, 0);
        var velocity = new Vector3(4.5f, 0, 0);
        for (var frame = 0; frame < framesPerSecond; frame++)
        {
            position += velocity / framesPerSecond;
            if (_reports.IsDue(position, Quaternion.Identity, velocity, 1f / framesPerSecond)) (heard, sent) = (position, sent + 1);
            Assert.True(Vector3.Distance(position, heard) < 0.1f, $"At {position}, heard {heard}");
        }

        Assert.InRange(sent, 50, 101);
    }

    [Fact]
    public void Standing_is_told_once_and_again_after_a_reset()
    {
        Assert.True(Report(new Vector3(4.5f, 0, 0)));
        Assert.True(Report(Vector3.Zero));
        Assert.False(Report(Vector3.Zero));
        _reports.Reset();
        Assert.True(Report(Vector3.Zero));

        bool Report(Vector3 velocity) => _reports.IsDue(Vector3.One, Quaternion.Identity, velocity, 0.02f);
    }
}
