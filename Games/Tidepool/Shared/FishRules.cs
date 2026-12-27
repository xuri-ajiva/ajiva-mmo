using System.Numerics;

namespace Tidepool;

/// <summary>How special a fish's weight is.</summary>
public enum WeightBand : u8
{
    Normal,
    Trophy,
    Record,
}

/// <summary>The players' <see cref="GameData.Stats"/>, by their id.</summary>
public enum StatId : u8
{
    Reel,
    Line,
    Rod,
    Market,
    Luck,
    Bite,
}

/// <summary>What bites, how heavy it is, how hard it fights, and what things cost.</summary>
public static class FishRules
{
    public const i32 StatCount = 6;

    /// <summary>For the network, on top of the time a player has to hook a fish.</summary>
    public const i32 HookGraceMs = 250;

    /// <summary>The fish lets go so long after that time.</summary>
    public const i32 BiteExtraMs = 400;

    public const i32 FightTimeoutSeconds = 180;

    /// <summary>How much fish there is in a place, of 1: what a catch takes, and what comes back in a second.</summary>
    public const f32 StockMin = 0.2f, StockPerCatch = 0.05f, StockPerSecond = 0.004f;

    private const f64 FrenzyLuck = 0.75, StructureBiteFactor = 0.6;

    /// <summary>What all cards of a stat amount to.</summary>
    public static f64 Effect(StatId stat, f64 total)
    {
        var cap = GameData.Instance.Stats[(i32)stat].Cap;
        return cap * (1 - Math.Exp(-total / cap));
    }

    /// <summary>How hard the fish fights, of 1; heavy ones harder.</summary>
    public static f64 Difficulty(Species species, f64 pounds)
    {
        var median = Math.Sqrt(species.TypicalLo * species.TypicalHi);
        var extra = 0.25 * Math.Max(Math.Log(pounds / median), 0) / Math.Log(species.RecordLb / median);
        return Math.Min(species.Difficulty / 100.0 + extra, 1);
    }

    public static FightRules FightFor(Species species, f64 difficulty, f64 rod, f64 reel, f64 line) => new(
        BarHeight: Round(0.20 * (1 + rod), 6),
        Fill: Round(0.0025 * (1 + reel), 6),
        Drain: Round(0.0022 * (1 + 0.6 * difficulty) * (1 - line), 6),
        Speed: Round(0.6 + 0.9 * difficulty, 6),
        Rest: Round(1.3 - 0.7 * difficulty, 6),
        species.Fight);

    /// <summary>How long a player has to hook the fish.</summary>
    public static i32 HookWindowMs(Species species) => (i32)Round(Math.Clamp(1500 - species.Difficulty * 10.0, 500, 1500), 0);

    /// <summary>Seconds from casting to the bite.</summary>
    /// <param name="drawn">From 0 up to, but not, 1.</param>
    public static f64 BiteDelay(f64 drawn, f64 bite, f64 stock, bool frenzy, bool structure)
    {
        var delay = (3 + drawn * 12) * (1 - bite) * (1 + (1 - stock) * 1.5);
        if (frenzy) delay *= 0.5;
        if (structure) delay *= StructureBiteFactor;
        return Math.Max(delay, 1.5);
    }

    public static bool IsOnStructure(Vector2 at) => GameData.Instance.Structures.Any(structure =>
        Math.Sqrt((at.X - structure.X) * (at.X - structure.X) + (at.Y - structure.Y) * (at.Y - structure.Y)) <= structure.R);

    /// <summary>What bites in a zone. Luck and a frenzy bring rare ones.</summary>
    public static Species Pick(Zone zone, f64 luck, bool frenzy, SplitMix random)
    {
        Species? picked = null;
        var least = f64.PositiveInfinity;
        foreach (var species in GameData.Instance.Species)
        {
            if (species.Zone != zone) continue;
            var weight = species.SpawnWeight * (1 + (luck + (frenzy ? FrenzyLuck : 0)) * species.Rarity);
            var key = -Math.Log(1 - random.NextDouble()) / weight;
            if (key < least) (picked, least) = (species, key);
        }

        return picked!;
    }

    /// <returns>In hundredths of a pound.</returns>
    public static (i32 Weight, WeightBand Band) RollWeight(Species species, f64 luck, SplitMix random)
    {
        var (drawn, a, b) = (random.NextDouble(), random.NextDouble(), random.NextDouble());
        var (pounds, band) = drawn < 0.0005 * (1 + 2 * luck)
            ? (species.RecordLb * (0.85 + 0.15 * a), WeightBand.Record)
            : drawn < 0.0105 * (1 + luck)
                ? (species.TypicalHi + (species.RecordLb - species.TypicalHi) * 0.6 * a, WeightBand.Trophy)
                : (Typical(), WeightBand.Normal);
        return ((i32)Round(Round(pounds, pounds < 10 ? 2 : 1) * 100, 0), band);

        f64 Typical()
        {
            var middle = (Math.Log(species.TypicalLo) + Math.Log(species.TypicalHi)) / 2;
            var spread = Math.Log(species.TypicalHi / species.TypicalLo) / 2.5631;
            var normal = Math.Sqrt(-2 * Math.Log(1 - a)) * Math.Cos(Math.Tau * b);
            return Math.Max(Math.Min(Math.Exp(middle + spread * normal), species.TypicalHi * 1.35), 0.2);
        }
    }

    /// <summary>In cents.</summary>
    public static i64 ValueOf(Species species, i32 weight, f64 market) =>
        species.Price is { } price ? (i64)Round(weight / 100.0 * price * (1 + market) * 100, 0) : 0;

    /// <summary>In cents: a dollar a pound for those that must be released.</summary>
    public static i64 BountyOf(Species species, i32 weight) => species.IsReleased ? weight : 0;

    /// <summary>In cents. Every box of a tier makes the next one dearer.</summary>
    public static i64 PriceOf(BoxTier box, i32 bought)
    {
        var dearer = 1 + 0.12 * bought;
        return (i64)Round(box.BasePrice * 100.0 * dearer * Math.Sqrt(dearer), 0);
    }

    /// <summary>The chances of a card for each rarity.</summary>
    /// <param name="sinceEpic">Boxes of the tier since the last with an epic card or better.</param>
    public static (f64 Rare, f64 Epic, f64 Legendary) OddsOf(BoxTier box, i32 sinceEpic, i32 sinceLegendary)
    {
        var (epic, legendary) = (box.PEpic, box.PLegendary);
        if (box.EpicSoft is { } soft && sinceEpic >= soft)
            epic += (sinceEpic - soft + 1) * Math.Max(0.34 - box.PEpic, 0) / Math.Max(box.EpicPity - soft, 1);
        if (box is { PLegendary: > 0, LegendarySoft: { } from, LegendaryPity: { } pity } && sinceLegendary >= from)
            legendary += (sinceLegendary - from + 1) * Math.Max(0.34 - box.PLegendary, 0) / Math.Max(pity - from, 1);
        legendary = Math.Min(legendary, 1);
        epic = Math.Min(epic, 1 - legendary);
        return (Math.Min(box.PRare, 1 - legendary - epic), epic, legendary);
    }

    public static f64 BoostOf(Rarity rarity, f64 drawn) => Round(rarity.BoostLo + drawn * (rarity.BoostHi - rarity.BoostLo), 3);

    /// <summary>More than 15 changes of the button in a second; such a catch counts, but is told nobody.</summary>
    public static bool LooksInhuman(i32 toggles, i32 ticks) => toggles / Math.Max(ticks / (f64)Fight.TickRate, 1) > 15;

    /// <summary>Whether a fight took about as long as it lasted, so was neither worked out nor played in slow motion.</summary>
    public static bool TookItsTime(i32 ticks, f64 seconds)
    {
        var played = ticks / (f64)Fight.TickRate;
        return played <= seconds + 1.5 && seconds <= played * 1.15 + 3;
    }

    private static f64 Round(f64 value, i32 digits)
    {
        var scale = Math.Pow(10, digits);
        return Math.Round(value * scale, MidpointRounding.AwayFromZero) / scale;
    }
}
