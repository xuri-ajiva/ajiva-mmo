using System.Numerics;

namespace Tidepool;

/// <summary>Where one can fish, by how far out it is.</summary>
public enum Zone : u8
{
    Shore,
    Nearshore,
    Offshore,
}

/// <summary>A rectangle of whole map cells; the maximum is outside.</summary>
public readonly record struct CellRect(f64 MinX, f64 MaxX, f64 MinY, f64 MaxY)
{
    public bool Contains(f64 x, f64 y) => x >= MinX && x < MaxX && y >= MinY && y < MaxY;
}

/// <summary>
/// The coast as a formula: land in the west, then shore water, nearshore and offshore. Piers stick out of it, and each town
/// has a fish house on land and a dock next to it. Where players can go is <see cref="TerrainMap.Tidepool"/>, made from this.
/// </summary>
public static class Coast
{
    public const f64 ShoreWidth = 500, OffshoreX = 4500;
    public const i32 Towns = 10, Piers = 20;

    private const f64 Cell = TerrainMap.CellSize;
    private const f64 TownSpacing = 1000, FirstTown = 500;
    private const f64 PierSpacing = 500, FirstPier = 250, PierCells = 8;
    private const f64 HouseInland = 60, DockSouth = 40, DockCells = 3;

    /// <summary>Land is west of this.</summary>
    public static f64 XAt(f64 y) => 1000 + 120 * Math.Sin(Math.Tau * y / 2500) + 60 * Math.Sin(Math.Tau * y / 900);

    public static bool IsLand(f64 x, f64 y) => x < XAt(y);

    public static bool IsInWorld(f64 x, f64 y) => x >= 0 && y >= 0 && x <= TideWorld.Size && y <= TideWorld.Size;

    /// <summary>Of water; land has none.</summary>
    public static Zone ZoneAt(f64 x, f64 y) =>
        x < XAt(y) + ShoreWidth ? Zone.Shore : x < OffshoreX ? Zone.Nearshore : Zone.Offshore;

    public static bool IsOpenWater(f64 x, f64 y) => !IsLand(x, y) && !IsOnPier(x, y) && !IsOnDock(x, y);

    /// <summary>The fish house of a town, where one sells and buys.</summary>
    public static Vector2 HouseOf(i32 town)
    {
        var y = FirstTown + TownSpacing * town;
        return new Vector2((f32)(XAt(y) - HouseInland), (f32)y);
    }

    public static CellRect DockOf(i32 town) => Strip(FirstTown + TownSpacing * town + DockSouth, DockCells);

    public static CellRect Pier(i32 pier) => Strip(FirstPier + PierSpacing * pier, PierCells);

    public static bool IsOnDock(f64 x, f64 y) => DockOf(NearestTown(y - DockSouth)).Contains(x, y);

    public static bool IsOnPier(f64 x, f64 y)
    {
        var pier = Round((y - FirstPier) / PierSpacing);
        return pier is >= 0 and < Piers && Pier((i32)pier).Contains(x, y);
    }

    public static bool IsNearHouse(Vector2 at, f64 radius)
    {
        var y = FirstTown + TownSpacing * NearestTown(at.Y);
        var (toX, toY) = (at.X - (XAt(y) - HouseInland), at.Y - y);
        return toX * toX + toY * toY <= radius * radius;
    }

    public static i32 NearestTown(f64 y) => (i32)Math.Clamp(Round((y - FirstTown) / TownSpacing), 0, Towns - 1);

    /// <summary>A row of cells out over the water, from the one with the coastline.</summary>
    private static CellRect Strip(f64 y, f64 cells)
    {
        var minY = Math.Floor(y / Cell) * Cell;
        var minX = Math.Floor(XAt(minY + Cell / 2) / Cell) * Cell;
        return new CellRect(minX, minX + cells * Cell, minY, minY + Cell);
    }

    private static f64 Round(f64 value) => Math.Round(value, MidpointRounding.AwayFromZero);
}
