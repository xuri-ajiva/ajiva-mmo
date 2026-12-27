using System.Numerics;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// What stands and lies beside a <see cref="RoadShape"/>: a wood on the bank to the left, single trees on the hill to the
/// right, posts along both edges, a fence around the meadow, grass and fallen leaves. The ground itself is a model,
/// <c>"road"</c> in a <c>*.shape.json</c>; whatever a level changes there, it has to set here too.
/// </summary>
public sealed class RoadsideGenerator : LevelGenerator
{
    private const f32 ProbeSpacing = 13;

    private static readonly RoadShape Usual = new();

    private static readonly NumberField Length = new("length", Usual.Length, 20, 2000, "Metres of road ahead of the origin");
    private static readonly NumberField Before = new("before", Usual.Before, 0, 1000, "Metres of road behind it");
    private static readonly NumberField Width = new("width", Usual.Width, 2, 30, "Metres of asphalt");
    private static readonly NumberField Shoulder = new("shoulder", Usual.Shoulder, 0, 10, "Metres of gravel on the right");
    private static readonly NumberField FirstBend = new("firstBend", Usual.FirstBend, -180, 180, "Degrees to the right");
    private static readonly NumberField FirstBendAt = new("firstBendAt", Usual.FirstBendAt, 0, 2000, "Metres to its middle");
    private static readonly NumberField SecondBend = new("secondBend", Usual.SecondBend, -180, 180, "Degrees to the left");
    private static readonly NumberField SecondBendAt = new("secondBendAt", Usual.SecondBendAt, 0, 2000, "Metres to its middle");
    private static readonly NumberField BendLength = new("bendLength", Usual.BendLength, 1, 500, "Metres that a bend takes");
    private static readonly NumberField BankHeight = new("bankHeight", Usual.BankHeight, -5, 20, "Metres of the bank above the road");
    private static readonly NumberField HillHeight = new("hillHeight", Usual.HillHeight, -50, 100, "Metres of the hill above the road");
    private static readonly NumberField HillDistance = new("hillDistance", Usual.HillDistance, 5, 500, "Metres to its top");
    private static readonly NumberField Reach = new("reach", Usual.Reach, 10, 500, "Metres of ground on both sides");

    private static readonly NumberField Spacing = new("spacing", 4.6f, 1, 50, "Metres from tree to tree in the wood");
    private static readonly NumberField Depth = new("depth", 55, 0, 500, "Metres that the wood goes back from the road");
    private static readonly NumberField PostSpacing = new("postSpacing", 25, 2, 200, "Metres from post to post along the road");
    private static readonly NumberField PostsFrom = new("postsFrom", 17, -1000, 2000, "Metres along the road to the first posts");
    private static readonly NumberField FenceDistance = new("fenceDistance", 13, 1, 200, "Metres from the road's middle to the fence");
    private static readonly NumberField GrassPerMetre = new("grassPerMetre", 9, 0, 200, "Tufts for each metre of the meadow's edge");
    private static readonly NumberField BankGrassPerMetre = new("bankGrassPerMetre", 9, 0, 200, "Tufts for each metre of the bank's edge");
    private static readonly NumberField LeavesPerMetre = new("leavesPerMetre", 2.4f, 0, 50, "Patches of leaves for each metre of the left edge");
    private static readonly NumberField CoverUntil = new("coverUntil", 60, 0, 2000, "Metres along the road up to where grass and leaves lie");

    private static readonly NumberField Probes = new("probes", 0, 0, 16, "Reflection probes along the road, for its surface to mirror what is not on the screen", whole: true);

    private static readonly SlotField Trees = new("trees", GeneratorSlotKind.Geometry, "Prefabs for the wood", many: true);
    private static readonly SlotField EdgeTrees = new("edgeTrees", GeneratorSlotKind.Geometry, "Prefabs for its first row, leaning to +X", many: true, optional: true);
    private static readonly SlotField HillTrees = new("hillTrees", GeneratorSlotKind.Geometry, "Prefabs for single trees on the hill", many: true, optional: true);
    private static readonly SlotField Bushes = new("bushes", GeneratorSlotKind.Geometry, "Prefabs", many: true, optional: true);
    private static readonly SlotField Grass = new("grass", GeneratorSlotKind.Geometry, "Prefabs of tufts, for the meadow", many: true, optional: true);
    private static readonly SlotField BankGrass = new("bankGrass", GeneratorSlotKind.Geometry, "Prefabs of tufts, for the bank", many: true, optional: true);
    private static readonly SlotField Leaves = new("leaves", GeneratorSlotKind.Geometry, "Prefabs of patches", many: true, optional: true);
    private static readonly SlotField Post = new("post", GeneratorSlotKind.Geometry, "Prefab at the road's edge, facing +Z", optional: true);
    private static readonly SlotField FencePost = new("fencePost", GeneratorSlotKind.Geometry, "Prefab", optional: true);

    public override string Name => "roadside";

    public override IReadOnlyList<GeneratorField> Fields { get; } =
    [
        Length, Before, Width, Shoulder, FirstBend, FirstBendAt, SecondBend, SecondBendAt, BendLength, BankHeight, HillHeight, HillDistance, Reach,
        Spacing, Depth, PostSpacing, PostsFrom, FenceDistance, GrassPerMetre, BankGrassPerMetre, LeavesPerMetre, CoverUntil, Probes,
        Trees, EdgeTrees, HillTrees, Bushes, Grass, BankGrass, Leaves, Post, FencePost,
    ];

    private static RoadShape RoadOf(GeneratorInput input) => new(input[Length], input[Before], input[Width], input[Shoulder], input[FirstBend],
        input[FirstBendAt], input[SecondBend], input[SecondBendAt], input[BendLength], input[BankHeight], input[HillHeight], input[HillDistance],
        input[Reach]);

    public override (Vector3 Min, Vector3 Max) Bounds(GeneratorInput input)
    {
        var road = RoadOf(input);
        var (min, max) = (new Vector2(f32.MaxValue), new Vector2(f32.MinValue));
        foreach (var (middle, _) in road.Path) (min, max) = (Vector2.Min(min, middle), Vector2.Max(max, middle));
        var tallest = 0f;
        foreach (var slot in (SlotField[])[Trees, EdgeTrees, HillTrees])
            foreach (var tree in input[slot]) tallest = MathF.Max(tallest, input.BoundsOf(tree).Max.Y * 1.25f);
        var rise = MathF.Max(MathF.Max(road.HillHeight, 0), MathF.Max(road.BankHeight, 0) + road.Reach * 0.07f) + 2;
        return (new Vector3(min.X - road.Reach, -4 + MathF.Min(road.HillHeight, 0), min.Y - road.Reach),
            new Vector3(max.X + road.Reach, rise + tallest, max.Y + road.Reach));
    }

    public override void Generate(GeneratorInput input, GeneratorRandom random, GeneratedLevel level)
    {
        var road = RoadOf(input);
        var left = -road.Width / 2 - road.Shoulder / 3;
        var right = road.Width / 2 + road.Shoulder;
        PlaceWood(random.Fork(0));
        PlaceHill(random.Fork(1));
        PlacePosts();
        PlaceFence(random.Fork(2));
        PlaceCover(random.Fork(3));
        for (var i = 0; i < input.Whole(Probes); i++)
        {
            var place = road.At(i * ProbeSpacing, 0);
            level.Probe($"Road{i}", new Vector3(place.X, 1.6f, place.Y), new Vector3(ProbeSpacing * 1.5f, 12, ProbeSpacing * 1.5f), ProbeSpacing * 0.4f,
                skipsInside: true);
        }

        void PlaceWood(GeneratorRandom from)
        {
            var spacing = input[Spacing];
            var edge = input[EdgeTrees].Count > 0 ? input[EdgeTrees] : input[Trees];
            for (var along = -road.Before; along < road.Length; along += spacing)
            {
                for (var back = 2.2f; back < input[Depth]; back += spacing * 0.9f)
                {
                    var place = road.At(along + from.Between(-0.4f, 0.4f) * spacing, left - back - from.Between(0f, 0.7f) * spacing);
                    var (first, size, turn, grows) = (back < 3, from.Between(0.75f, 1.2f), from.Between(0f, 360f), from.Chance(0.86f));
                    var tree = from.Pick(first ? edge : input[Trees]);
                    // Trees at the edge lean over the road, where there is light.
                    if (first) turn = -Heading(along) + from.Between(-35f, 35f);
                    if (grows && IsBeside(place, back)) Stand(tree, place, turn, size, GeneratedCollision.Bodies);
                    if (input[Bushes].Count == 0 || !from.Chance(back < 8 ? 0.6f : 0.25f)) continue;
                    var under = road.At(along + from.Between(0f, 1f) * spacing, left - back - from.Between(0f, 1f) * spacing);
                    if (IsBeside(under, back)) Stand(from.Pick(input[Bushes]), under, from.Between(0f, 360f), from.Between(0.6f, 1.2f), GeneratedCollision.None);
                }
            }

            // Behind a bend, a place left of one part of the road can be on another part.
            bool IsBeside(Vector2 place, f32 back) => road.Nearest(place).Right < left - MathF.Min(back, 2) * 0.8f;
        }

        void PlaceHill(GeneratorRandom from)
        {
            if (input[HillTrees].Count == 0) return;
            for (var along = -road.Before; along < road.Length; along += 13)
            {
                for (var i = 0; i < 3; i++)
                {
                    var place = road.At(along + from.Between(0f, 13f), right + from.Between(24f, road.Reach * 0.9f));
                    var (tree, turn, size) = (from.Pick(input[HillTrees]), from.Between(0f, 360f), from.Between(0.7f, 1.2f));
                    if (from.Chance(0.55f) && road.Nearest(place).Right > right + 18) Stand(tree, place, turn, size, GeneratedCollision.Bodies);
                }
            }
        }

        void PlacePosts()
        {
            var post = input.One(Post);
            if (post.IsEmpty) return;
            for (var along = input[PostsFrom]; along < road.Length; along += input[PostSpacing])
            {
                Stand(post, road.At(along, right + 0.35f), -Heading(along), 1, GeneratedCollision.Bodies);
                Stand(post, road.At(along, left - 0.35f), -Heading(along), 1, GeneratedCollision.Bodies);
            }
        }

        void PlaceFence(GeneratorRandom from)
        {
            var post = input.One(FencePost);
            if (post.IsEmpty) return;
            for (var along = -road.Before; along < road.Length; along += 4)
            {
                var place = road.At(along, input[FenceDistance] + from.Between(-0.1f, 0.1f));
                var turn = from.Between(0f, 360f);
                if (road.Nearest(place).Right > right + 2) Stand(post, place, turn, from.Between(0.92f, 1.08f), GeneratedCollision.Bodies);
            }
        }

        void PlaceCover(GeneratorRandom from)
        {
            var start = -MathF.Min(road.Before, 6);
            var metres = MathF.Max(MathF.Min(input[CoverUntil], road.Length) - start, 0);
            Scatter(input[Grass], (i32)(metres * input[GrassPerMetre]), right - 0.05f, 9);
            Scatter(input[BankGrass], (i32)(metres * input[BankGrassPerMetre]), left - 0.25f, 6);
            Scatter(input[Leaves], (i32)(metres * input[LeavesPerMetre]), left + 0.45f, 5.5f);

            // More of them near the road, where one sees them, and where it is wide they get fewer.
            void Scatter(IReadOnlyList<AssetId> kinds, i32 count, f32 edge, f32 width)
            {
                if (kinds.Count == 0) return;
                for (var i = 0; i < count; i++)
                {
                    var (along, share) = (start + metres * from.Fraction() * from.Between(0.35f, 1f), from.Fraction());
                    var place = road.At(along, edge + (edge < 0 ? -1 : 1) * width * share * share);
                    Stand(from.Pick(kinds), place, from.Between(0f, 360f), from.Between(0.6f, 1.25f), GeneratedCollision.None, castShadows: false);
                }
            }
        }

        // The road's heading there, turned around the vertical axis from -Z.
        f32 Heading(f32 along)
        {
            var share = (f32 middle) => Math.Clamp((along - middle) / road.BendLength + 0.5f, 0, 1);
            return road.FirstBend * share(road.FirstBendAt) - road.SecondBend * share(road.SecondBendAt);
        }

        void Stand(AssetId geometry, Vector2 place, f32 turn, f32 size, GeneratedCollision collision, bool castShadows = true)
        {
            var beside = road.Nearest(place).Right;
            // On the asphalt or on the gravel, the ground is below them.
            var height = MathF.Max(road.GroundHeight(place, beside), beside > left && beside < right ? road.RoadHeight(beside) : f32.MinValue);
            level.Place(geometry, new Vector3(place.X, height, place.Y), GeneratorMath.Yaw(turn), new Vector3(size), collision, castShadows: castShadows);
        }
    }
}
