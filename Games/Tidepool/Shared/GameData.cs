using System.Text.Json;

namespace Tidepool;

public sealed record Species(i32 Id, Zone Zone, string Name, f64 TypicalLo, f64 TypicalHi, f64 RecordLb, f64? Price, i32 Rarity,
    FightStyle Fight, i32 Difficulty, i32 SpawnWeight)
{
    /// <summary>Protected ones bring a bounty at once instead of going into the cooler.</summary>
    public bool IsReleased => Price is null;
}

public sealed record Rarity(i32 Id, string Name, string Color, f64 BoostLo, f64 BoostHi);

/// <summary>Something that boxes improve. The more one has, the less another card adds, up to <paramref name="Cap"/>.</summary>
public sealed record Stat(i32 Id, string Key, string Name, string Description, f64 Cap);

/// <param name="Price">In dollars.</param>
/// <param name="Cooler">How many fish it holds.</param>
public sealed record BoatModel(i32 Level, string Name, i64 Price, i32 Cooler);

/// <param name="BoatLevel">What a player must have to buy one.</param>
/// <param name="EpicPity">At the latest after so many boxes without one, a card is at least epic.</param>
/// <param name="EpicSoft">From here on it gets likelier.</param>
public sealed record BoxTier(i32 Tier, string Name, i32 BoatLevel, i64 BasePrice, f64 PRare, f64 PEpic, f64 PLegendary, i32 EpicPity,
    i32? EpicSoft, i32? LegendaryPity, i32? LegendarySoft, i32? MaxBought);

public sealed record ZoneInfo(Zone Id, string Name, i64 DexReward);

/// <summary>Something fish gather at.</summary>
public sealed record Structure(string Kind, f64 X, f64 Y, f64 R);

/// <summary>The game's fish and goods, from the MMO server challenge's <c>game_data.json</c>.</summary>
public sealed record GameData(IReadOnlyList<ZoneInfo> Zones, IReadOnlyList<Rarity> Rarities, IReadOnlyList<Stat> Stats,
    IReadOnlyList<BoatModel> Boats, IReadOnlyList<BoxTier> Boxes, IReadOnlyList<Species> Species, IReadOnlyList<Structure> Structures)
{
    /// <summary>How far one can cast, and how far from a fish house one can trade.</summary>
    public const f32 CastRange = 80, TradeRange = 60;

    public static GameData Instance { get; } = Load();

    private static GameData Load()
    {
        using var stream = typeof(GameData).Assembly.GetManifestResourceStream("game_data.json")!;
        return JsonSerializer.Deserialize<GameData>(stream,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
    }
}
