using System.Numerics;
using Engine.Client.Renderer.Shadows;
using Xunit;

namespace Tests.Client.Renderer;

public sealed class SphereGridTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(40, 3)]
    [InlineData(3000, 0)]
    [InlineData(3000, 5)]
    public void Finds_the_same_as_looking_at_every_sphere(int count, int large)
    {
        var random = new Random(count + large);
        var grid = new SphereGrid();
        for (var round = 0; round < 3; round++) // Filled again, it forgets the last spheres.
        {
            var spheres = Enumerable.Range(0, count).Select(i => new Vector4(Place(80), i < large ? 4 + random.NextSingle() * 10 : random.NextSingle() * 4)).ToArray();
            grid.Fill(spheres);
            var found = 0;
            for (var i = 0; i < 500; i++)
            {
                var (center, radius) = (Place(100), i % 50 == 0 ? 300 : random.NextSingle() * 8);
                var expected = spheres.Any(s => Vector3.Distance(center, new Vector3(s.X, s.Y, s.Z)) < radius + s.W);
                Assert.Equal(expected, grid.Touches(center, radius));
                if (expected) found++;
            }

            Assert.InRange(found, 1, 499);
        }

        Vector3 Place(float reach) => new Vector3(random.NextSingle() - 0.5f, (random.NextSingle() - 0.5f) / 4, random.NextSingle() - 0.5f) * 2 * reach;
    }

    [Fact]
    public void Empty_it_touches_nothing_and_far_out_it_still_finds_what_is_there()
    {
        var grid = new SphereGrid();
        Assert.False(grid.Touches(Vector3.Zero, 1000));

        var far = new Vector3(1e8f, -1e8f, 1e8f);
        grid.Fill([new Vector4(far, 1), new Vector4(0, 0, 0, 1)]);
        Assert.True(grid.Touches(far, 1));
        Assert.True(grid.Touches(new Vector3(0, 2.5f, 0), 2));
        Assert.False(grid.Touches(new Vector3(0, 50, 0), 2));
    }
}
