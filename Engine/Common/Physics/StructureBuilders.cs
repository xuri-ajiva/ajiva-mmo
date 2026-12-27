using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>Ready-made structures for tests and demos.</summary>
public static class StructureBuilders
{
    /// <summary>
    /// A house standing on y = 0, centred on x and z: walls of 1 m blocks around a <paramref name="width"/> by
    /// <paramref name="depth"/> floor, <paramref name="rows"/> blocks high, and a roof of four slabs. The bottom row is
    /// anchored. The front and back walls (along x) run the full width; the side walls fit between them.
    /// </summary>
    public static IEnumerable<StructurePiece> BlockHouse(i32 width = 6, i32 depth = 6, i32 rows = 3, f32 wall = 0.3f,
        f32 roof = 0.3f)
    {
        f32 halfWidth = width / 2f, halfDepth = depth / 2f;
        var inner = depth - 2 * wall;
        var sideBlocks = Math.Max(1, (i32)MathF.Round(inner));
        for (var row = 0; row < rows; row++)
        {
            var y = row + 0.5f;
            var anchored = row == 0;
            for (var x = 0; x < width; x++)
            {
                var cx = -halfWidth + x + 0.5f;
                yield return Block(new Vector3(cx, y, -halfDepth + wall / 2), new Vector3(0.5f, 0.5f, wall / 2), anchored);
                yield return Block(new Vector3(cx, y, halfDepth - wall / 2), new Vector3(0.5f, 0.5f, wall / 2), anchored);
            }

            var length = inner / sideBlocks;
            for (var z = 0; z < sideBlocks; z++)
            {
                var cz = -halfDepth + wall + (z + 0.5f) * length;
                yield return Block(new Vector3(-halfWidth + wall / 2, y, cz), new Vector3(wall / 2, 0.5f, length / 2), anchored);
                yield return Block(new Vector3(halfWidth - wall / 2, y, cz), new Vector3(wall / 2, 0.5f, length / 2), anchored);
            }
        }

        var slab = new Vector3(halfWidth / 2, roof / 2, halfDepth / 2);
        for (var i = 0; i < 4; i++)
        {
            var center = new Vector3(i % 2 == 0 ? -halfWidth / 2 : halfWidth / 2, rows + roof / 2, i < 2 ? -halfDepth / 2 : halfDepth / 2);
            yield return Block(center, slab, false);
        }
    }

    /// <summary>A box piece centred at <paramref name="center"/>.</summary>
    public static StructurePiece Block(Vector3 center, Vector3 halfExtents, bool anchored) =>
        new(ConvexHull.Box(halfExtents).Transformed(new RigidTransform(center, Quaternion.Identity)), anchored);
}
