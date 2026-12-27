using System.Numerics;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// A country road that starts at the origin towards -Z, bends twice, and lies between a wooded bank on its left and a
/// meadow that rises to a hill on its right. What makes the ground and what stands things on it use the same one.
/// </summary>
/// <param name="Length">In metres. It also goes on for <paramref name="Before"/> metres behind the origin.</param>
/// <param name="Width">Of the asphalt, in metres.</param>
/// <param name="Shoulder">Of the gravel on the right, in metres. On the left there is a third of it.</param>
/// <param name="FirstBend">In degrees, to the right.</param>
/// <param name="FirstBendAt">How far along its middle is, in metres.</param>
/// <param name="SecondBend">In degrees, to the left.</param>
/// <param name="BendLength">How long each bend takes, in metres.</param>
/// <param name="BankHeight">Of the bank above the road, in metres.</param>
/// <param name="HillHeight">Of the hill above the road, in metres, <paramref name="HillDistance"/> metres away.</param>
/// <param name="Reach">How far the ground goes on both sides, in metres.</param>
public sealed record RoadShape(
    f32 Length = 150, f32 Before = 25, f32 Width = 4.6f, f32 Shoulder = 1.1f, f32 FirstBend = 24, f32 FirstBendAt = 24,
    f32 SecondBend = 60, f32 SecondBendAt = 66, f32 BendLength = 36, f32 BankHeight = 1.3f, f32 HillHeight = 11,
    f32 HillDistance = 75, f32 Reach = 95)
{
    /// <summary>Metres between two of <see cref="Path"/>.</summary>
    public const f32 Step = 1;

    private const f32 Camber = 0.02f;

    /// <summary>Where the middle of the road goes, seen from above (X and Z), and its direction there.</summary>
    public IReadOnlyList<(Vector2 Middle, Vector2 Along)> Path => field ??= Trace();

    private List<(Vector2, Vector2)> Trace()
    {
        List<(Vector2, Vector2)> path = [];
        var place = new Vector2(0, Before);
        for (var along = -Before; along <= Length; along += Step)
        {
            var heading = FirstBend * Share(along, FirstBendAt) - SecondBend * Share(along, SecondBendAt);
            var (sin, cos) = GeneratorMath.SinCos(heading);
            var direction = new Vector2(sin, -cos);
            path.Add((place, direction));
            place += direction * Step;
        }

        return path;

        f32 Share(f32 along, f32 middle) => Smooth((along - middle) / BendLength + 0.5f);
    }

    /// <summary>Where the road is, some metres along it from the origin and to the right of its middle.</summary>
    public Vector2 At(f32 along, f32 right)
    {
        var at = Math.Clamp((along + Before) / Step, 0, Path.Count - 1.001f);
        var (index, share) = ((i32)at, at - (i32)at);
        var (from, to) = (Path[index], Path[index + 1]);
        var direction = from.Along + (to.Along - from.Along) * share;
        return from.Middle + (to.Middle - from.Middle) * share + new Vector2(-direction.Y, direction.X) * right;
    }

    /// <summary>How far along the road the nearest place of its middle is, and how far to the right of it.</summary>
    public (f32 Along, f32 Right) Nearest(Vector2 place)
    {
        var (best, nearest) = (0, f32.MaxValue);
        for (var i = 0; i < Path.Count; i++)
        {
            var way = place - Path[i].Middle;
            var distance = way.X * way.X + way.Y * way.Y;
            if (distance < nearest) (best, nearest) = (i, distance);
        }

        var (middle, along) = Path[best];
        var offset = place - middle;
        var onRight = offset.X * -along.Y + offset.Y * along.X;
        var ahead = offset.X * along.X + offset.Y * along.Y;
        // Past an end the distance is not only sideways.
        if (best == 0 || best == Path.Count - 1) onRight = onRight < 0 ? -MathF.Sqrt(nearest) : MathF.Sqrt(nearest);
        return (best * Step - Before + ahead, onRight);
    }

    /// <summary>The height of the asphalt and the gravel, some metres to the right of the middle.</summary>
    public f32 RoadHeight(f32 right) => -MathF.Abs(right) * Camber;

    /// <summary>The height of the ground at a place. Below the road it is lower than that.</summary>
    public f32 GroundHeight(Vector2 place) => GroundHeight(place, Nearest(place).Right);

    public f32 GroundHeight(Vector2 place, f32 right)
    {
        var half = Width / 2;
        var edge = right < 0 ? half + Shoulder / 3 : half + Shoulder;
        var beyond = MathF.Abs(right) - edge;
        if (beyond < -0.6f) return RoadHeight(right) - 0.25f;

        // Meets the gravel a little above its outer edge, unevenly.
        var bumps = Noise(place * 1.3f) - 0.5f;
        var height = RoadHeight(edge) + 0.04f * bumps - 0.02f + MathF.Min(beyond, 0) * 0.35f;
        if (beyond <= 0) return height;
        var hills = (Noise(place * 0.11f + new Vector2(9.5f, 3.5f)) - 0.5f) * Smooth(beyond / 12);
        height += bumps * 0.12f * Smooth(beyond / 1.5f);
        return right < 0
            ? height + BankHeight * Smooth((beyond - 0.2f) / 3.6f) + MathF.Max(beyond - 3, 0) * 0.07f + hills * 1.6f
            : height - 0.12f * Smooth(beyond / 0.8f) + HillHeight * Smooth(beyond / HillDistance) + hills * 0.9f;
    }

    /// <summary>From 0 to 1, with a grid of 1.</summary>
    public static f32 Noise(Vector2 at)
    {
        var (x, z) = ((i32)MathF.Floor(at.X), (i32)MathF.Floor(at.Y));
        var (s, t) = (Smooth(at.X - x), Smooth(at.Y - z));
        var near = Corner(x, z) + (Corner(x + 1, z) - Corner(x, z)) * s;
        var far = Corner(x, z + 1) + (Corner(x + 1, z + 1) - Corner(x, z + 1)) * s;
        return near + (far - near) * t;

        static f32 Corner(i32 x, i32 z) => (GeneratorRandom.Mix((u32)x, (u32)z) >> 40) * (1f / (1 << 24));
    }

    /// <summary>From 0 to 1 without a corner at either end.</summary>
    private static f32 Smooth(f32 share)
    {
        var t = Math.Clamp(share, 0, 1);
        return t * t * (3 - 2 * t);
    }
}
