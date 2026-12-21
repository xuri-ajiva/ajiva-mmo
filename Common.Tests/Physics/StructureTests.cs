using System.Numerics;
using Common.Physics;
using Xunit;

namespace Common.Tests.Physics;

public sealed class StructureTests
{
    /// <summary>
    /// A wall of 1 m blocks, 4 wide and 3 high, standing on its bottom row; then a tower of 3. Holes keep a wall
    /// together; a slice through the top makes what is above it come loose as one group.
    /// </summary>
    [Fact]
    public void Cuts_keep_what_reaches_an_anchor_and_free_what_does_not()
    {
        var wall = new Structure(Blocks(width: 4, height: 3));
        Assert.Equal(12, wall.Count);
        Assert.Equal(4, wall.BondsOf(5).Count); // an inner block: left, right, below, above; corners don't count
        Assert.Equal(2, wall.BondsOf(0).Count);
        Assert.Empty(wall.LooseGroups());

        // A laser through the middle of block (1, 1): it falls apart into pieces around the hole, all still held.
        var beam = HullCutter.Cylinder(0.3f, 5);
        var alongZ = new RigidTransform(new Vector3(1.5f, 1.5f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2));
        var hole = wall.Cut(HullCutter.PlanesOf(beam, alongZ), beam.ComputeBounds(alongZ));
        Assert.Equal([5], hole.Removed);
        Assert.InRange(hole.Added.Count, 4, 12);
        Assert.Empty(hole.Loose);

        // A slice through the top row: the four tops come loose together, the rest stands.
        var top = wall.Slice(CutPlane.Through(new Vector3(0, 2.5f, 0), Vector3.UnitY));
        Assert.Equal(4, top.Removed.Count);
        var loose = Assert.Single(top.Loose);
        Assert.Equal(4, loose.Length);
        foreach (var index in loose) Assert.True(wall.Pieces[index]!.Bounds.Min.Y > 2.5f);
        wall.Detach(loose);
        Assert.Empty(wall.LooseGroups());

        // A tower cut in the middle of its second block: one and a half blocks come off as one body.
        var tower = new Structure(Blocks(width: 1, height: 3));
        var off = Assert.Single(tower.Slice(CutPlane.Through(new Vector3(0, 1.5f, 0), Vector3.UnitY)).Loose);
        Assert.Equal(2, off.Length);
        Assert.Equal(1.5f - Structure.Kerf / 2, off.Sum(i => tower.Pieces[i]!.Hull.ComputeMass(1).Mass), 1e-3f);

        // A slice a hair below the top leaves a sliver too thin to keep: debris, not a piece.
        var block = new Structure(Blocks(width: 1, height: 1));
        var shaved = block.Slice(CutPlane.Through(new Vector3(0, 1 - Structure.Kerf / 2 - 0.0005f, 0), Vector3.UnitY));
        Assert.Single(shaved.Debris);
        Assert.Empty(shaved.Loose);
    }

    private static IEnumerable<StructurePiece> Blocks(i32 width, i32 height)
    {
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var at = new RigidTransform(new Vector3(x + 0.5f, y + 0.5f, 0), Quaternion.Identity);
            yield return new StructurePiece(ConvexHull.Box(new Vector3(0.5f)).Transformed(at), Anchored: y == 0);
        }
    }
}
