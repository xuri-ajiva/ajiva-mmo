using System.Numerics;
using Xunit;

namespace Tidepool.Tests;

/// <summary>
/// The rules give the same results as the MMO server challenge's own code (its commit 6df619e): the numbers here were
/// computed by that code, from the same draws.
/// </summary>
public sealed class RulesTests
{
    private const u64 Empty = 0xcbf29ce484222325;

    private static readonly GameData Data = GameData.Instance;
    private static readonly TerrainMap Map = TerrainMap.Tidepool;

    /// <summary>FNV-1a, a number at a time.</summary>
    private static void Add(ref u64 hash, u64 value)
    {
        for (var i = 0; i < 8; i++) hash = (hash ^ (u8)(value >> i * 8)) * 0x100000001b3;
    }

    private static void Add(ref u64 hash, f64 value) => Add(ref hash, (u64)Math.Round(value * 1e9, MidpointRounding.AwayFromZero));

    [Fact]
    public void The_map_is_the_same()
    {
        var hash = Empty;
        foreach (var cell in Map.Masks) Add(ref hash, (u64)cell);
        Assert.Equal(11644892783820922154UL, hash);
    }

    [Fact]
    public void The_hotspot_goes_the_same_way()
    {
        var path = new HotspotPath(42, Map);
        Check(1432.1681211134364, 4959.487923343191);
        Assert.False(path.Seek(HotspotPath.Ticks - 1));
        Assert.True(path.Seek(HotspotPath.Ticks));
        Check(1281.0455853859442, 1963.2966779125372);
        path.Seek(100 * HotspotPath.Ticks + 5);
        Check(1240.462926019096, 1725.2574188025792);

        void Check(f64 x, f64 y)
        {
            Assert.Equal(x, path.Exact.X, 1e-6);
            Assert.Equal(y, path.Exact.Y, 1e-6);
        }
    }

    [Fact]
    public void Players_move_the_same_to_the_last_bit()
    {
        var random = new SplitMix(7);
        var hash = Empty;
        var at = Vector2.Zero;
        for (var walk = 0; walk < 200; walk++)
        {
            Craft craft;
            do
            {
                at = new Vector2((f32)(random.NextDouble() * 3000), (f32)(random.NextDouble() * 10_000));
                craft = (Craft)random.Below(4);
            } while (!Map.Allows(at, craft));

            for (var turn = 0; turn < 20; turn++)
            {
                var direction = TerrainMap.Unit(new Vector2((f32)(random.NextDouble() * 2 - 1), (f32)(random.NextDouble() * 2 - 1)));
                for (var tick = 0; tick < 30; tick++) at = Map.Move(at, direction, craft);
                Add(ref hash, (u64)BitConverter.SingleToUInt32Bits(at.X));
                Add(ref hash, (u64)BitConverter.SingleToUInt32Bits(at.Y));
            }
        }

        Assert.Equal(7251455314456739079UL, hash);
    }

    [Fact]
    public void Fights_end_the_same()
    {
        var random = new SplitMix(9);
        var hash = Empty;
        var won = 0;
        for (var i = 0; i < 500; i++)
        {
            var difficulty = random.NextDouble();
            var species = Data.Species[i % Data.Species.Count];
            var rules = FishRules.FightFor(species, difficulty, random.NextDouble() * 0.35, random.NextDouble() * 0.6,
                random.NextDouble() * 0.35) with { Style = (FightStyle)(i % 5) };
            var seed = (u32)(random.Next() >> 32);
            var toggles = new List<u16>();
            for (var tick = 0; tick < 7000;) toggles.Add((u16)(tick += 1 + random.Below(40)));
            var (landed, ticks) = Fight.Replay(seed, rules, toggles.ToArray());
            if (landed) won++;
            Add(ref hash, (u64)ticks);
            Add(ref hash, landed ? 1UL : 0);
        }

        Assert.Equal((27, 14713486876135508337UL), (won, hash));
    }

    [Fact]
    public void Fish_weigh_cost_and_fight_the_same()
    {
        var random = new SplitMix(11);
        var hash = Empty;
        foreach (var species in Data.Species)
        {
            for (var i = 0; i < 400; i++)
            {
                var luck = random.NextDouble();
                var (weight, band) = FishRules.RollWeight(species, luck, new SplitMix(random.Next()));
                Add(ref hash, (u64)weight);
                Add(ref hash, (u64)band);
                Add(ref hash, (u64)FishRules.ValueOf(species, weight, luck * 0.5));
                Add(ref hash, (u64)FishRules.BountyOf(species, weight));
                Add(ref hash, FishRules.Difficulty(species, weight / 100.0));
                Add(ref hash, (u64)FishRules.HookWindowMs(species));
            }
        }

        Assert.Equal(9057853952129058149UL, hash);
    }

    [Fact]
    public void Boxes_cost_the_same_and_have_the_same_odds()
    {
        var hash = Empty;
        foreach (var box in Data.Boxes)
        {
            for (var bought = 0; bought < 40; bought++)
            {
                Add(ref hash, (u64)FishRules.PriceOf(box, bought));
                var (rare, epic, legendary) = FishRules.OddsOf(box, bought % box.EpicPity, bought);
                Add(ref hash, rare);
                Add(ref hash, epic);
                Add(ref hash, legendary);
            }
        }

        Assert.Equal(3443589572239907846UL, hash);
    }

    [Fact]
    public void Places_are_the_same()
    {
        var random = new SplitMix(13);
        var hash = Empty;
        for (var i = 0; i < 1000; i++)
        {
            Add(ref hash, FishRules.BiteDelay(random.NextDouble(), random.NextDouble() * 0.6, 0.2 + 0.8 * random.NextDouble(),
                random.Below(2) == 1, random.Below(2) == 1));
            var (x, y) = (random.NextDouble() * 10_000, random.NextDouble() * 10_000);
            var at = new Vector2((f32)x, (f32)y);
            Add(ref hash, (u64)Coast.ZoneAt(x, y));
            Add(ref hash, Coast.IsOpenWater(x, y) ? 1UL : 0);
            Add(ref hash, FishRules.IsOnStructure(at) ? 1UL : 0);
            Add(ref hash, Coast.IsNearHouse(at, 600) ? 1UL : 0);
            Add(ref hash, (u64)UseTable.Roll(random.NextDouble()));
        }

        Assert.Equal(16713345383234728759UL, hash);
    }

    [Fact]
    public void Species_bite_by_their_weight()
    {
        var random = new SplitMix(5);
        const i32 casts = 20_000;
        var bites = Enumerable.Range(0, casts).Select(_ => FishRules.Pick(Zone.Shore, 0, frenzy: false, random).Id).CountBy(id => id).ToDictionary();
        var shore = Data.Species.Where(species => species.Zone == Zone.Shore).ToArray();
        var total = shore.Sum(species => species.SpawnWeight);
        foreach (var species in shore)
            Assert.Equal(species.SpawnWeight / (f64)total, bites[species.Id] / (f64)casts, 0.015);
        Assert.Equal(shore.Length, bites.Count);
    }

    [Fact]
    public void Places_survive_the_way_to_the_world_and_back()
    {
        foreach (var at in (Vector2[])[new(0, 0), new(1234.5f, 9999), new(5000, 5000)])
            Assert.True(Vector2.Distance(at, TideWorld.FromWorld(TideWorld.ToWorld(at))) < 0.01f);
    }
}
