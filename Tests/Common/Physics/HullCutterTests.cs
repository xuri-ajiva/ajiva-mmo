using System.Numerics;
using Engine.Common.Physics;
using Xunit;

namespace Tests.Common.Physics;

public sealed class HullCutterTests
{
    /// <summary>Volume is kept and pieces are closed convex hulls (they are built through the checks of FromPolyhedron).</summary>
    [Fact]
    public void Slices_and_holes_keep_volume_and_survive_degenerate_cuts()
    {
        var cube = ConvexHull.Box(new Vector3(0.5f)); // 1 m³

        var (below, above) = HullCutter.Slice(cube, CutPlane.Through(new Vector3(0, 0.25f, 0), Vector3.UnitY));
        Assert.Equal(0.75f, Volume(below!), 1e-4f);
        Assert.Equal(0.25f, Volume(above!), 1e-4f);

        // Along a face: nothing is cut off. Through two opposite edges, and through three vertices.
        var (whole, nothing) = HullCutter.Slice(cube, CutPlane.Through(new Vector3(0, 0.5f, 0), Vector3.UnitY));
        Assert.Same(cube, whole);
        Assert.Null(nothing);
        var (half1, half2) = HullCutter.Slice(cube, new CutPlane(Vector3.Normalize(new Vector3(1, 1, 0)), 0));
        Assert.Equal(0.5f, Volume(half1!), 1e-4f);
        Assert.Equal(0.5f, Volume(half2!), 1e-4f);
        var (rest, tip) = HullCutter.Slice(cube, new CutPlane(Vector3.Normalize(new Vector3(1, 1, 1)), 0.5f / MathF.Sqrt(3)));
        Assert.Equal(5 / 6f, Volume(rest!), 1e-4f); // x + y + z = 0.5 passes three vertices: the tip has legs of 1 m
        Assert.Equal(1 / 6f, Volume(tip!), 1e-4f);

        var random = new Random(7);
        for (var i = 0; i < 50; i++)
        {
            var normal = Vector3.Normalize(new Vector3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f));
            var (a, b) = HullCutter.Slice(cube, new CutPlane(normal, (random.NextSingle() - 0.5f) * 0.8f));
            Assert.Equal(1, (a is null ? 0 : Volume(a)) + (b is null ? 0 : Volume(b)), 1e-3f);
        }

        // A round hole through a wall: pieces and what was taken add up to the wall; the 12-gon's area is 3 r².
        var wall = ConvexHull.Box(new Vector3(1, 1, 0.1f));
        const f32 radius = 0.3f;
        var beam = HullCutter.Cylinder(radius, 5);
        var alongZ = new RigidTransform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2));
        var pieces = HullCutter.Subtract(wall, HullCutter.PlanesOf(beam, alongZ), out var removed);
        Assert.InRange(pieces.Count, 4, 12);
        Assert.Equal(3 * radius * radius * 0.2f, Volume(removed!), 1e-4f);
        Assert.Equal(Volume(wall), pieces.Sum(Volume) + Volume(removed!), 1e-3f);

        // A second hole overlapping the first, cut into every piece of the first.
        var shifted = alongZ with { Position = new Vector3(0.35f, 0.1f, 0) };
        var second = pieces.SelectMany(p => HullCutter.Subtract(p, HullCutter.PlanesOf(beam, shifted), out _)).ToList();
        Assert.True(second.Count > pieces.Count);
        Assert.True(second.Sum(Volume) < pieces.Sum(Volume));

        // A tool larger than the piece takes all; one that misses takes nothing.
        Assert.Empty(HullCutter.Subtract(cube, HullCutter.PlanesOf(ConvexHull.Box(new Vector3(2)), RigidTransform.Identity), out var all));
        Assert.Equal(1, Volume(all!), 1e-4f);
        var missed = HullCutter.Subtract(cube, HullCutter.PlanesOf(beam, alongZ with { Position = new Vector3(5, 0, 0) }), out var none);
        Assert.Same(cube, Assert.Single(missed));
        Assert.Null(none);
    }

    private static f32 Volume(ConvexHull hull) => hull.ComputeMass(1).Mass;
}
