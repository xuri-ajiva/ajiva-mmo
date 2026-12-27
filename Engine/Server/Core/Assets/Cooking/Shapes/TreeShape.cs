using System.Numerics;
using Engine.Common.Core.Assets.Generation;

namespace Engine.Server.Core.Assets.Cooking.Shapes;

/// <summary>A tree in winter: a trunk that divides four times, down to twigs, with few leaves left on them.</summary>
/// <param name="Height">In metres, about.</param>
/// <param name="Radius">Of the trunk at its foot, in metres.</param>
/// <param name="CrownStart">The share of the trunk that has no branches.</param>
/// <param name="CrownWidth">Length of the longest branches, as a share of the height.</param>
/// <param name="Branches">On the trunk.</param>
/// <param name="Spread">Degrees between a branch and what it grows from.</param>
/// <param name="Lift">How much branches turn up on their way; below 0 they hang.</param>
/// <param name="Crooked">How much everything strays from a straight line.</param>
/// <param name="Lean">How many metres the trunk leans over per metre of height, towards +X.</param>
/// <param name="Leaves">How many leaves a twig has on average; below 1, the share of twigs that has one.</param>
/// <param name="Needles">Twigs are sprays of needles, as wide as this in metres; 0 for trees that have none.</param>
internal sealed record TreeShape(f32 Height = 16, f32 Radius = 0.22f, f32 CrownStart = 0.35f, f32 CrownWidth = 0.32f, i32 Branches = 24,
    f32 Spread = 48, f32 Lift = 0.12f, f32 Crooked = 0.1f, f32 Lean = 0, f32 Leaves = 0, f32 LeafSize = 0.07f, f32 Needles = 0)
{
    private const i32 Twig = 4;

    /// <summary>Sprays of needles grow right on the branches.</summary>
    private const i32 Spray = 2;

    private const f32 SpraysPerMetre = 13;

    private static readonly i32[] Segments = [16, 8, 5, 3, 1];
    private static readonly i32[] Sides = [12, 6, 4, 3, 0];

    /// <summary>Per metre of what they grow from.</summary>
    private static readonly f32[] ChildrenPerMetre = [0, 2.6f, 4.6f, 8f];

    public void Build(ShapeMesh wood, ShapeMesh leaves, GeneratorRandom random)
    {
        var start = Vector3.Normalize(new Vector3(Lean, 1, 0));
        Grow(new Vector3(0, -0.3f, 0), start, Height, Radius, 0, wood, leaves, random);
    }

    private void Grow(Vector3 from, Vector3 direction, f32 length, f32 radius, i32 level, ShapeMesh wood, ShapeMesh leaves, GeneratorRandom random)
    {
        if (level == (Needles > 0 ? Spray : Twig))
        {
            AddTwig(from, direction, length, radius, wood, random);
            // The first is at the tip, others are further down.
            for (var more = Leaves; more > 0; more--)
            {
                var at = more == Leaves ? length : length * random.Between(0.1f, 0.9f);
                if (random.Chance(more)) AddLeaf(leaves, from + direction * at, direction, LeafSize * random.Between(0.7f, 1.3f), random);
            }

            return;
        }

        var segments = Segments[level];
        Span<(Vector3 At, f32 Radius)> points = stackalloc (Vector3, f32)[segments + 1];
        var crooked = Crooked * (level == 0 ? 0.35f : 1f + 0.5f * level);
        for (var i = 0; i <= segments; i++)
        {
            var share = i / (f32)segments;
            // The foot of a trunk widens into its roots.
            var foot = level == 0 ? 1 + 0.7f * MathF.Exp(-share * Height / 0.45f) : 1;
            points[i] = (from, radius * foot * (1 - share * (level == 0 ? 0.82f : 0.75f)));
            var stray = new Vector3(random.Between(-1f, 1f), random.Between(-1f, 1f), random.Between(-1f, 1f)) * crooked;
            direction = Vector3.Normalize(direction + stray + Vector3.UnitY * (level == 0 ? 0.02f : Lift));
            from += direction * (length / segments);
        }

        wood.Tube(points, Sides[level], capped: false);

        var count = level == 0 ? Branches : (i32)((Needles > 0 ? SpraysPerMetre : ChildrenPerMetre[level]) * length + 0.5f);
        var turn = random.Between(0f, 360f);
        for (var i = 0; i < count; i++)
        {
            var place = (i + random.Between(0.1f, 0.9f)) / count;
            var share = level == 0 ? CrownStart + (0.99f - CrownStart) * place : 0.15f + 0.84f * place;
            var at = share * segments;
            var index = Math.Min((i32)at, segments - 1);
            var along = Vector3.Normalize(points[index + 1].At - points[index].At);
            var thickness = f32.Lerp(points[index].Radius, points[index + 1].Radius, at - index);

            // The angle at which plants spread their leaves, so that they shade each other least.
            turn += 137.5f + random.Between(-25f, 25f);
            var side = Vector3.Normalize(Vector3.Cross(along, MathF.Abs(along.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
            side = Vector3.Transform(side, Quaternion.CreateFromAxisAngle(along, f32.DegreesToRadians(turn)));
            var (sin, cos) = MathF.SinCos(f32.DegreesToRadians(Spread * random.Between(0.7f, 1.2f)));
            var childLength = level switch
            {
                // Widest a third up the crown.
                0 => Height * CrownWidth * (Needles > 0 ? 1.05f - place : 0.35f + 0.65f * MathF.Sin(MathF.PI * MathF.Pow(1.02f - place * 0.93f, 1.5f))),
                1 when Needles > 0 => Needles * 2.6f * (1.2f - place),
                3 => random.Between(0.18f, 0.42f),
                _ => length * 0.52f * (1 - 0.6f * place),
            } * random.Between(0.75f, 1.2f);
            var childRadius = MathF.Min(thickness * 0.65f, level == 3 ? 0.0036f : childLength * 0.017f + 0.0015f);
            Grow(Vector3.Lerp(points[index].At, points[index + 1].At, at - index), along * cos + side * sin, childLength, childRadius,
                level + 1, wood, leaves, random);
        }
    }

    /// <summary>Two blades that cross, thin or as wide as the needles reach. There are thousands of them.</summary>
    private void AddTwig(Vector3 from, Vector3 direction, f32 length, f32 radius, ShapeMesh wood, GeneratorRandom random)
    {
        var half = Needles > 0 ? Needles / 2 : radius;
        var side = Vector3.Normalize(Vector3.Cross(direction, new Vector3(random.Between(-1f, 1f), random.Between(-1f, 1f), random.Between(-1f, 1f)) + new Vector3(0.01f)));
        foreach (var across in (ReadOnlySpan<Vector3>)[side, Vector3.Cross(direction, side)])
        {
            var normal = Vector3.Cross(across, direction);
            foreach (var facing in (ReadOnlySpan<f32>)[1, -1])
            {
                var a = wood.Vertex(from - across * half * facing, normal * facing);
                var b = wood.Vertex(from + across * half * facing, normal * facing);
                var c = wood.Vertex(from + direction * length, normal * facing);
                wood.Triangle(a, b, c);
            }
        }
    }

    /// <summary>Folded along its middle, for a material that shows both sides.</summary>
    public static void AddLeaf(ShapeMesh leaves, Vector3 stem, Vector3 direction, f32 length, GeneratorRandom random)
    {
        var across = Vector3.Cross(direction, new Vector3(random.Between(-1f, 1f), random.Between(0.2f, 1f), random.Between(-1f, 1f)));
        AddLeaf(leaves, stem, direction, Vector3.Normalize(across), length, random);
    }

    public static void AddLeaf(ShapeMesh leaves, Vector3 stem, Vector3 direction, Vector3 across, f32 length, GeneratorRandom random)
    {
        var up = Vector3.Cross(across, direction);
        var (width, fold, curl) = (length * random.Between(0.26f, 0.36f), random.Between(0.1f, 0.5f), random.Between(-0.25f, 0.35f));
        foreach (var side in (ReadOnlySpan<f32>)[1, -1])
        {
            var outward = across * side + up * fold;
            var normal = Vector3.Normalize(Vector3.Cross(outward, direction) * side);
            var bottom = leaves.Vertex(stem, normal);
            var low = leaves.Vertex(stem + direction * (length * 0.3f) + outward * width, normal);
            var high = leaves.Vertex(stem + direction * (length * 0.68f) + outward * (width * 0.8f) + up * (curl * length * 0.4f), normal);
            var tip = leaves.Vertex(stem + direction * length + up * (curl * length), normal);
            if (side > 0) leaves.Quad(bottom, low, high, tip);
            else leaves.Quad(bottom, tip, high, low);
        }
    }
}
