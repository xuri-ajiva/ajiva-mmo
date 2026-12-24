using System.Numerics;

namespace Tidepool;

/// <summary>What a player goes with. Each can be in other parts of the map.</summary>
public enum Craft : u8
{
    Foot,

    /// <summary>Everyone has one; for shore water.</summary>
    Skiff,

    /// <summary>Also for nearshore water.</summary>
    BayBoat,

    /// <summary>For all water.</summary>
    OffshoreBoat,
}

/// <summary>Which <see cref="Craft"/> can be in each cell of the world.</summary>
/// <param name="cells">Row by row, a bit per craft.</param>
/// <param name="hotspots">A bit per craft; the hotspot is only in cells that allow one of them.</param>
public sealed class TerrainMap(u8[] cells, u8 hotspots)
{
    public const i32 CellSize = 25, Cells = 400;

    /// <summary>The game's map, made from the <see cref="Coast"/>.</summary>
    public static TerrainMap Tidepool { get; } = FromCoast();

    /// <summary>Everyone on foot everywhere, for tests.</summary>
    public static TerrainMap Open()
    {
        var cells = new u8[Cells * Cells];
        Array.Fill(cells, (u8)1);
        return new TerrainMap(cells, 0xF);
    }

    public ReadOnlySpan<u8> Masks => cells;

    public bool Allows(f32 x, f32 y, Craft craft) => (cells[CellOf(x, y)] >> (i32)craft & 1) != 0;

    public bool Allows(Vector2 at, Craft craft) => Allows(at.X, at.Y, craft);

    public static i32 CellOf(f32 x, f32 y) => Index(y) * Cells + Index(x);

    private static i32 Index(f32 at) => (i32)Math.Clamp(MathF.Floor(at / CellSize), 0, Cells - 1);

    private static i32 Index(f64 at) => (i32)Math.Clamp(Math.Floor(at / CellSize), 0, Cells - 1);

    public bool AllowsHotspot(f64 x, f64 y) => IsHot(Index(y) * Cells + Index(x));

    private bool IsHot(i32 cell) => (cells[cell] & hotspots) != 0;

    /// <summary>The middle of the nearest cell for the hotspot, or the place itself if its cell is one.</summary>
    public (f64 X, f64 Y) NearestForHotspot(f64 x, f64 y)
    {
        if (AllowsHotspot(x, y)) return (x, y);
        var (best, nearest) = ((x, y), f64.PositiveInfinity);
        for (var cell = 0; cell < cells.Length; cell++)
        {
            if (!IsHot(cell)) continue;
            var (middleX, middleY) = ((cell % Cells + 0.5) * CellSize, (cell / Cells + 0.5) * CellSize);
            var distance = Math.Sqrt((middleX - x) * (middleX - x) + (middleY - y) * (middleY - y));
            if (distance < nearest) (best, nearest) = ((middleX, middleY), distance);
        }

        return best;
    }

    /// <summary>
    /// One tick of movement. Into a cell that doesn't allow the craft it slides along the edge or stops. Servers and
    /// predicting clients work out the same, to the last bit.
    /// </summary>
    /// <param name="direction">A unit vector or zero; see <see cref="Unit"/>.</param>
    public Vector2 Move(Vector2 start, Vector2 direction, Craft craft)
    {
        var to = new Vector2(Along(start.X, direction.X), Along(start.Y, direction.Y));
        if (Allows(to, craft)) return to;
        if (direction.X != 0 && Allows(to.X, start.Y, craft)) return start with { X = to.X };
        if (direction.Y != 0 && Allows(start.X, to.Y, craft)) return start with { Y = to.Y };
        return start;

        static f32 Along(f32 at, f32 direction) => Math.Clamp(at + direction * TideWorld.Step, 0, TideWorld.Size);
    }

    /// <summary>The direction of a vector of any length; zero if it has none.</summary>
    public static Vector2 Unit(Vector2 direction)
    {
        var length = MathF.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
        return length > 1e-6f && f32.IsFinite(length) ? new Vector2(direction.X / length, direction.Y / length) : Vector2.Zero;
    }

    private static TerrainMap FromCoast()
    {
        var cells = new u8[Cells * Cells];
        for (var cell = 0; cell < cells.Length; cell++)
        {
            var (x, y) = ((cell % Cells + 0.5) * CellSize, (cell / Cells + 0.5) * CellSize);
            cells[cell] = Coast.IsOnDock(x, y) ? AnyCraft
                : Coast.IsOnPier(x, y) || Coast.IsLand(x, y) ? Of(Craft.Foot)
                : Coast.ZoneAt(x, y) switch
                {
                    Zone.Shore => (u8)(Of(Craft.Skiff) | Of(Craft.BayBoat) | Of(Craft.OffshoreBoat)),
                    Zone.Nearshore => (u8)(Of(Craft.BayBoat) | Of(Craft.OffshoreBoat)),
                    _ => Of(Craft.OffshoreBoat),
                };
        }

        return new TerrainMap(cells, Of(Craft.Skiff));
    }

    private const u8 AnyCraft = 0xF;

    private static u8 Of(Craft craft) => (u8)(1 << (i32)craft);
}
