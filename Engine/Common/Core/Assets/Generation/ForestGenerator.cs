using System.Numerics;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>A round patch of forest around the origin, on flat ground.</summary>
public sealed class ForestGenerator : LevelGenerator
{
    private const f32 LargestTree = 1.35f, LargestPlant = 1.6f;

    private static readonly NumberField Radius = new("radius", 60, 5, 500, "Metres from the middle to the edge");
    private static readonly NumberField Spacing = new("spacing", 7, 2, 50, "Metres from tree to tree");
    private static readonly NumberField Density = new("density", 0.85f, 0, 1, "How many of the places for a tree have one");
    private static readonly NumberField Clearings = new("clearings", 3, 0, 50, "Places without trees", whole: true);
    private static readonly NumberField ClearingRadius = new("clearingRadius", 9, 1, 100, "Metres from the middle of a clearing to its edge");
    private static readonly NumberField PlantsPerTree = new("plantsPerTree", 0.5f, 0, 10, "How much grows under the trees");
    private static readonly NumberField RocksPerTree = new("rocksPerTree", 0.35f, 0, 10, "How many rocks lie around");
    private static readonly NumberField RockSize = new("rockSize", 1.4f, 0.1f, 20, "Metres across for the largest rocks");
    private static readonly SlotField Trees = new("trees", GeneratorSlotKind.Geometry, "Prefabs; things collide with the parts that have a body", many: true);
    private static readonly SlotField Plants = new("plants", GeneratorSlotKind.Geometry, "Prefabs; nothing collides with them", many: true, optional: true);
    private static readonly SlotField Rocks = new("rocks", GeneratorSlotKind.Geometry, "Meshes with their middle at the origin", many: true, optional: true);
    private static readonly SlotField RockMaterial = new("rockMaterial", GeneratorSlotKind.Material, "For rocks that are meshes", optional: true);

    public override string Name => "forest";

    public override IReadOnlyList<GeneratorField> Fields { get; } =
    [
        Radius, Spacing, Density, Clearings, ClearingRadius, PlantsPerTree, RocksPerTree, RockSize, Trees, Plants, Rocks, RockMaterial,
    ];

    public override (Vector3 Min, Vector3 Max) Bounds(GeneratorInput input)
    {
        var (reach, height) = (0f, input[RockSize]);
        foreach (var (slot, scale) in ((SlotField, f32)[])[(Trees, LargestTree), (Plants, LargestPlant)])
        {
            foreach (var geometry in input[slot])
            {
                var (min, max) = input.BoundsOf(geometry);
                var across = Vector3.Max(Vector3.Abs(min), Vector3.Abs(max));
                reach = MathF.Max(reach, (across.X + across.Z) * scale);
                height = MathF.Max(height, max.Y * scale);
            }
        }

        var side = input[Radius] + MathF.Max(reach, input[RockSize]);
        return (new Vector3(-side, -input[RockSize], -side), new Vector3(side, height, side));
    }

    public override void Generate(GeneratorInput input, GeneratorRandom random, GeneratedLevel level)
    {
        var (radius, spacing) = (input[Radius], input[Spacing]);
        var clearings = PickClearings(input, random.Fork(0));
        var (trees, plants, rocks) = (random.Fork(1), random.Fork(2), random.Fork(3));

        // One place in each cell of a grid, off its middle by so little that neighbours stay half a cell apart.
        var cells = (i32)(radius / spacing) + 1;
        for (var z = -cells; z <= cells; z++)
        {
            for (var x = -cells; x <= cells; x++)
            {
                var place = new Vector2(x + trees.Between(-0.25f, 0.25f), z + trees.Between(-0.25f, 0.25f)) * spacing;
                var (grows, turn, size) = (trees.Chance(input[Density]), trees.Between(0f, 360f), trees.Between(0.75f, LargestTree));
                var tree = trees.Pick(input[Trees]);
                if (LengthSquared(place) > radius * radius) continue;
                if (grows && !clearings.Any(clearing => IsIn(clearing, place)))
                    level.Place(tree, new Vector3(place.X, 0, place.Y), GeneratorMath.Yaw(turn), new Vector3(size), GeneratedCollision.Bodies);
            }
        }

        var places = (i32)(4 * radius * radius / (spacing * spacing));
        Scatter(plants, input[Plants], input[PlantsPerTree], (geometry, place) =>
            level.Place(geometry, place, GeneratorMath.Yaw(plants.Between(0f, 360f)), new Vector3(plants.Between(0.7f, LargestPlant)),
                GeneratedCollision.None));
        Scatter(rocks, input[Rocks], input[RocksPerTree], (geometry, place) =>
        {
            // Many small ones and few large ones, all sunk into the ground.
            var part = rocks.Fraction();
            var across = input[RockSize] * (0.2f + 0.8f * part * part);
            var size = new Vector3(across, across * rocks.Between(0.45f, 0.8f), across * rocks.Between(0.6f, 1f));
            level.Place(geometry, place with { Y = size.Y * 0.2f }, GeneratorMath.Yaw(rocks.Between(0f, 360f)), input.ScaleTo(geometry, size),
                GeneratedCollision.All, input.One(RockMaterial));
        });

        void Scatter(GeneratorRandom from, IReadOnlyList<AssetId> geometry, f32 perTree, Action<AssetId, Vector3> place)
        {
            if (geometry.Count == 0) return;
            for (var i = 0; i < (i32)(places * perTree); i++)
            {
                var at = new Vector2(from.Between(-radius, radius), from.Between(-radius, radius));
                var kind = from.Pick(geometry);
                if (LengthSquared(at) <= radius * radius) place(kind, new Vector3(at.X, 0, at.Y));
            }
        }
    }

    private static List<(Vector2 Middle, f32 Radius)> PickClearings(GeneratorInput input, GeneratorRandom random)
    {
        List<(Vector2, f32)> clearings = [];
        for (var i = 0; i < input.Whole(Clearings); i++)
        {
            var reach = input[Radius] * 0.7f;
            clearings.Add((new Vector2(random.Between(-reach, reach), random.Between(-reach, reach)), input[ClearingRadius] * random.Between(0.6f, 1f)));
        }

        return clearings;
    }

    private static bool IsIn((Vector2 Middle, f32 Radius) clearing, Vector2 place) =>
        LengthSquared(place - clearing.Middle) < clearing.Radius * clearing.Radius;

    /// <summary>Not <see cref="Vector2.LengthSquared"/>, see <see cref="LevelGenerator"/>.</summary>
    private static f32 LengthSquared(Vector2 vector) => vector.X * vector.X + vector.Y * vector.Y;
}
