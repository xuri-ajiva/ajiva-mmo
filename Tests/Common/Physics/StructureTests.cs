using System.Numerics;
using Engine.Common.Physics;
using Xunit;

namespace Tests.Common.Physics;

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

        // A laser through the middle of block (1, 1): it falls apart into pieces around the hole. Those beside and
        // under it stay; the arc over it rests on too little and falls, and so does block 9 on top of that (P8b).
        var beam = HullCutter.Cylinder(0.3f, 5);
        var alongZ = new RigidTransform(new Vector3(1.5f, 1.5f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2));
        var hole = wall.Cut(HullCutter.PlanesOf(beam, alongZ), beam.ComputeBounds(alongZ));
        Assert.Equal([5], hole.Removed);
        Assert.InRange(hole.Added.Count, 4, 12);
        var fell = hole.Loose.SelectMany(g => g).ToHashSet();
        Assert.Contains(9, fell);
        foreach (var index in fell) Assert.True(wall.Pieces[index]!.Bounds.Min.Y > 1.45f, $"piece {index} under the hole's middle fell");
        Assert.Contains(hole.Added, index => !fell.Contains(index) && wall.Pieces[index]!.Bounds.Max.Y > 1.9f); // its sides stand
        wall.Detach(fell);

        // A slice through the top row: the four tops come loose together, the rest stands.
        var top = wall.Slice(CutPlane.Through(new Vector3(0, 2.5f, 0), Vector3.UnitY));
        Assert.Equal(3, top.Removed.Count);
        // The tops come off whole, as far as they hang together: block 9's gap splits them into two groups.
        Assert.Equal([1, 2], top.Loose.Select(g => g.Length).Order());
        var loose = top.Loose.SelectMany(g => g).ToArray();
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

    /// <summary>
    /// P8b: a slab on three posts. A beam through one post drops its top; the slab still rests on two thirds of what
    /// it did and stays. A second post cut leaves it a third, under the 40%: it falls.
    /// </summary>
    [Fact]
    public void A_slab_falls_once_too_little_of_its_support_is_left()
    {
        var post = new Vector3(0.2f, 1, 0.2f);
        var table = new Structure([
            StructureBuilders.Block(new Vector3(0, 1, 0), post, true),
            StructureBuilders.Block(new Vector3(2, 1, 0), post, true),
            StructureBuilders.Block(new Vector3(4, 1, 0), post, true),
            StructureBuilders.Block(new Vector3(2, 2.1f, 0), new Vector3(2.5f, 0.1f, 0.5f), false),
        ]);
        Assert.Equal(3 * 0.4f * 0.4f, table.Pieces[3]!.Support, 1e-3f);

        var beam = HullCutter.Cylinder(0.3f, 5);
        StructureCut Bore(f32 x)
        {
            var at = new RigidTransform(new Vector3(x, 1, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2));
            var cut = table.Cut(HullCutter.PlanesOf(beam, at), beam.ComputeBounds(at));
            table.Detach(cut.Loose.SelectMany(g => g));
            return cut;
        }

        var first = Bore(0);
        Assert.DoesNotContain(first.Loose, group => group.Contains(3));
        Assert.Contains(first.Loose, group => group.Any(i => table.Pieces[i] is null)); // the post's top fell
        Assert.NotNull(table.Pieces[3]);

        var second = Bore(4);
        Assert.Contains(second.Loose, group => group.SequenceEqual([3]));
        Assert.Null(table.Pieces[3]);

        // The codec keeps what pieces rested on, so a copy rebuilt from it falls the same.
        var copy = StructureCodec.Read(StructureCodec.Write(new Structure(Blocks(width: 2, height: 2)), [])).Structure;
        Assert.Equal(1, copy.Pieces[2]!.Support, 1e-3f);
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
