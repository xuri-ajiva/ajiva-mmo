namespace Tidepool;

/// <summary>The crab traps: an action once a second, whose reward the server draws from this table.</summary>
public static class UseTable
{
    public const i32 CooldownTicks = 20;

    public static readonly IReadOnlyList<(string Name, i32 Weight, i64 Cents)> Outcomes =
        [("common", 600, 1), ("uncommon", 250, 5), ("rare", 100, 25), ("epic", 40, 100), ("legendary", 9, 1000), ("mythic", 1, 10_000)];

    private static readonly f64 TotalWeight = Outcomes.Sum(outcome => outcome.Weight);

    /// <param name="drawn">From 0 up to, but not, 1.</param>
    public static i32 Roll(f64 drawn)
    {
        var reached = 0.0;
        for (var i = 0; i < Outcomes.Count; i++)
        {
            reached += Outcomes[i].Weight / TotalWeight;
            if (drawn < reached) return i;
        }

        return Outcomes.Count - 1;
    }
}
