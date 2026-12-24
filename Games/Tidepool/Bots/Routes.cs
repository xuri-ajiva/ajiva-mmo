using System.Numerics;

namespace Tidepool.Bots;

/// <summary>What to do next on a <see cref="Route"/>.</summary>
/// <param name="Board">Change to this craft first.</param>
/// <param name="Head">Then go straight to here; null at the goal.</param>
public readonly record struct Leg(Craft? Board, Vector2? Head);

/// <summary>
/// The shortest ways from everywhere to some cells, on foot and in the skiff: how many steps it is from each cell with
/// each craft. Many bots use the same.
/// </summary>
public sealed class Route
{
    private const i32 Size = TerrainMap.Cells, LookAhead = 64;
    private const u16 Unreachable = u16.MaxValue;

    private static readonly Craft[] Crafts = [Craft.Foot, Craft.Skiff];
    private static readonly TerrainMap Map = TerrainMap.Tidepool;

    private readonly u16[] _steps = new u16[Size * Size * 2];

    public Route(IEnumerable<i32> goals)
    {
        Array.Fill(_steps, Unreachable);
        var open = new Queue<(i32 Cell, Craft Craft)>();
        foreach (var goal in goals)
            foreach (var craft in Crafts) Reach(goal, craft, 0);
        while (open.TryDequeue(out var at))
        {
            var steps = (u16)(StepsFrom(at.Cell, at.Craft) + 1);
            foreach (var next in Neighbours(at.Cell)) Reach(next, at.Craft, steps);
            Reach(at.Cell, Other(at.Craft), steps);
        }

        void Reach(i32 cell, Craft craft, u16 steps)
        {
            if (!Map.Allows(MiddleOf(cell), craft) || StepsFrom(cell, craft) != Unreachable) return;
            _steps[cell * 2 + (i32)craft] = steps;
            open.Enqueue((cell, craft));
        }
    }

    public static Route To(Vector2 middle, f32 radius) =>
        new(Enumerable.Range(0, Size * Size).Where(cell => Vector2.Distance(MiddleOf(cell), middle) <= radius));

    public bool Reaches(Vector2 at, Craft craft) => StepsFrom(TerrainMap.CellOf(at.X, at.Y), craft) != Unreachable;

    public Leg Next(Vector2 at, Craft craft)
    {
        var cell = TerrainMap.CellOf(at.X, at.Y);
        if (StepsFrom(cell, craft) is 0 or Unreachable) return default;
        if (StepsFrom(cell, Other(craft)) < StepsFrom(cell, craft)) return new Leg(Other(craft), null);

        // The farthest cell on the way that a straight line reaches, so that bots seldom turn.
        i32? reached = null;
        var turn = 0;
        for (var i = 0; i < LookAhead; i++)
        {
            var steps = StepsFrom(cell, craft);
            if (steps == 0 || i > 0 && StepsFrom(cell, Other(craft)) < steps) break;
            // Taking turns among the ways gives a diagonal over open ground.
            var ways = Neighbours(cell).Where(next => StepsFrom(next, craft) < steps).ToArray();
            cell = ways[turn++ % ways.Length];
            if (reached is not null && !IsClear(at, MiddleOf(cell), craft)) break;
            reached = cell;
        }

        return new Leg(null, reached is { } to ? MiddleOf(to) : null);
    }

    /// <summary>Whether one can go there in a straight line.</summary>
    public static bool IsClear(Vector2 from, Vector2 to, Craft craft)
    {
        var steps = (i32)MathF.Ceiling(Vector2.Distance(from, to) / TideWorld.Step);
        for (var i = 1; i <= steps; i++)
            if (!Map.Allows(Vector2.Lerp(from, to, i / (f32)steps), craft)) return false;
        return true;
    }

    private u16 StepsFrom(i32 cell, Craft craft) => craft > Craft.Skiff ? Unreachable : _steps[cell * 2 + (i32)craft];

    private static Craft Other(Craft craft) => craft == Craft.Foot ? Craft.Skiff : Craft.Foot;

    private static Vector2 MiddleOf(i32 cell) => new Vector2(cell % Size + 0.5f, cell / Size + 0.5f) * TerrainMap.CellSize;

    private static IEnumerable<i32> Neighbours(i32 cell)
    {
        var (x, y) = (cell % Size, cell / Size);
        if (x + 1 < Size) yield return cell + 1;
        if (y + 1 < Size) yield return cell + Size;
        if (x > 0) yield return cell - 1;
        if (y > 0) yield return cell - Size;
    }
}
