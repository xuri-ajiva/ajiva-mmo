using System.Numerics;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// A flat floor around the origin that goes on for many kilometres, with its top at height 0. The tiles double in size
/// outwards, so that it takes few of them. Pairs of posts stand 1 m, 10 m, 100 m and so on along +x.
/// </summary>
public sealed class FloorGenerator : LevelGenerator
{
    private const f32 Thickness = 1;

    private static readonly NumberField Size = new("size", 32768, 64, 1_000_000, "Metres from one edge to the other, up to the next power of two of tiles");
    private static readonly NumberField Tile = new("tile", 16, 1, 1024, "Metres across for the tiles in the middle");
    private static readonly NumberField Solid = new("solidWithin", 700, 0, 1_000_000, "Things fall through tiles that are farther out");
    private static readonly SlotField Block = new("block", GeneratorSlotKind.Geometry, "The mesh of a tile and of a post, stretched to their size");
    private static readonly SlotField Material = new("material", GeneratorSlotKind.Material, "Of the floor");
    private static readonly SlotField PostMaterial = new("postMaterial", GeneratorSlotKind.Material, "Without one there are no posts", optional: true);

    public override string Name => "floor";
    public override IReadOnlyList<GeneratorField> Fields { get; } = [Size, Tile, Solid, Block, Material, PostMaterial];

    public override (Vector3 Min, Vector3 Max) Bounds(GeneratorInput input)
    {
        var half = Edge(input);
        return (new Vector3(-half, -Thickness, -half), new Vector3(half, MathF.Max(PostHeight(half), 1), half));
    }

    public override void Generate(GeneratorInput input, GeneratorRandom random, GeneratedLevel level)
    {
        var (tile, edge) = (input[Tile], Edge(input));
        AddTiles(tile, 0);
        for (var inner = 2 * tile; inner < edge; inner *= 2) AddTiles(inner, inner);

        if (input.One(PostMaterial) is not { IsEmpty: false } posts) return;
        for (var distance = 1f; distance < edge; distance *= 10)
        {
            var size = new Vector3(PostHeight(distance) / 8, PostHeight(distance), PostHeight(distance) / 8);
            foreach (var side in (ReadOnlySpan<f32>)[-1, 1])
                level.Box(input, Block, posts, new Vector3(distance, size.Y / 2, side * (0.2f + distance * 0.1f)), size);
        }

        // Four by four tiles, without the middle four where smaller ones are already.
        void AddTiles(f32 size, f32 inner)
        {
            for (var z = -2; z < 2; z++)
            {
                for (var x = -2; x < 2; x++)
                {
                    if (inner > 0 && x is -1 or 0 && z is -1 or 0) continue;
                    var middle = new Vector3((x + 0.5f) * size, -Thickness / 2, (z + 0.5f) * size);
                    var nearest = MathF.Max(MathF.Abs(middle.X), MathF.Abs(middle.Z)) - size / 2;
                    level.Box(input, Block, input.One(Material), middle, new Vector3(size, Thickness, size),
                        nearest < input[Solid] ? GeneratedCollision.All : GeneratedCollision.None, castShadows: false);
                }
            }
        }
    }

    private static f32 PostHeight(f32 distance) => 0.1f + distance * 0.04f;

    private static f32 Edge(GeneratorInput input)
    {
        var edge = 2 * input[Tile];
        while (edge * 2 < input[Size]) edge *= 2;
        return edge;
    }
}
