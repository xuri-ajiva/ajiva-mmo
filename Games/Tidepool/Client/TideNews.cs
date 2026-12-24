using System.Diagnostics;
using System.Globalization;

namespace Tidepool.Client;

public enum Tone
{
    Quiet,
    Good,
    Great,
    Bad,
}

/// <summary>The lines that say what happened, and the words for it.</summary>
public sealed class TideNews
{
    private const i32 Kept = 8;
    private const f64 Seconds = 9;

    private readonly List<(string Text, Tone Tone, i64 At)> _lines = [];

    /// <summary>Newest first, with how much of its time is left, of 1.</summary>
    public IEnumerable<(string Text, Tone Tone, f32 Left)> Lines => _lines.AsEnumerable().Reverse()
        .Select(line => (line.Text, line.Tone, (f32)(1 - Stopwatch.GetElapsedTime(line.At).TotalSeconds / Seconds)))
        .Where(line => line.Item3 > 0);

    public void Tell(string text, Tone tone)
    {
        if (_lines.Count >= Kept) _lines.RemoveAt(0);
        _lines.Add((text, tone, Stopwatch.GetTimestamp()));
    }

    private static Species Fish(i32 species) => GameData.Instance.Species[species];

    public static string Money(i64 cents) => string.Create(CultureInfo.InvariantCulture, $"${cents / 100.0:N2}");

    public static string Pounds(i32 weight) => string.Create(CultureInfo.InvariantCulture, $"{weight / 100.0:0.##} lb");

    public static string NameOf(Card card) => string.Create(CultureInfo.InvariantCulture,
        $"{GameData.Instance.Rarities[card.Rarity].Name} {GameData.Instance.Stats[(i32)card.Stat].Name} +{card.Boost * 100:0.#}%");

    private static string Of(WeightBand band) => band switch { WeightBand.Trophy => "trophy ", WeightBand.Record => "RECORD ", _ => "" };

    public static string OfTrap(u8 outcome)
    {
        var (name, _, cents) = UseTable.Outcomes[outcome];
        return $"Crab trap: {name}, {Money(cents)}";
    }

    public static string OfCatch(CatchReport report)
    {
        var text = $"Caught a {Of(report.Band)}{Fish(report.Species).Name}, {Pounds(report.Weight)}: " +
                   (report.Released ? $"released for a bounty of {Money(report.Cents)}" : $"worth {Money(report.Cents)}");
        if (report.First) text += ", your first";
        else if (report.Best) text += ", your heaviest";
        return report.Reward > 0 ? $"{text}. The zone is complete: {Money(report.Reward)}!" : text;
    }

    public static string OfLoss(LostReason reason, i32 species)
    {
        var fish = species >= 0 ? $"the {Fish(species).Name}" : "it";
        return reason switch
        {
            LostReason.Spooked => "Pulled in before anything bit",
            LostReason.Missed => $"Too late, {fish} is gone",
            LostReason.Moved => "Reeled in to move",
            LostReason.SpatOut => $"Nobody pulled, {fish} spat out the hook",
            LostReason.Escaped => $"{Capital(fish)} escaped",
            _ => "The line tore",
        };
    }

    public static string Of(NewsKind kind, string who, i32 species, i32 weight, WeightBand band, i32 detail) => kind switch
    {
        NewsKind.Catch => $"{who} caught a {Of(band)}{Fish(species).Name}, {Pounds(weight)}",
        NewsKind.Best => $"{who} has the heaviest {Fish(species).Name} of all, {Pounds(weight)}",
        NewsKind.Collection => $"{who} has caught every fish of {GameData.Instance.Zones[detail].Name}",
        NewsKind.Boat => $"{who} bought a {GameData.Instance.Boats[detail].Name}",
        NewsKind.LegendaryCard => $"{who} found a legendary card in a {GameData.Instance.Boxes[detail].Name}",
        _ => $"Fish are in a frenzy {(Zone)detail switch { Zone.Shore => "near the shore", Zone.Nearshore => "nearshore", _ => "offshore" }}",
    };

    public static string Of(Refusal why) => why switch
    {
        Refusal.BadState => "Not now",
        Refusal.TooSoon => "Not so fast",
        Refusal.WrongPlace => "Boats are at the docks",
        Refusal.NeedsBoat => "That takes a better boat",
        Refusal.CoolerFull => "The cooler is full: sell at a fish house",
        Refusal.TooFar => "Too far to cast",
        Refusal.NoWater => "There is no water there",
        Refusal.NotInTown => "Only at a fish house, on foot",
        Refusal.NothingToSell => "Nothing to sell",
        Refusal.AlreadyOwned => "You have that already",
        Refusal.NoMoney => "Not enough money",
        Refusal.SoldOut => "Sold out",
        _ => "That didn't work",
    };

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
