using Engine.Common.Core.Networking.Rpc;

namespace Tidepool.Server;

/// <summary>Whom the rules tell what. Calls to one player go to its <see cref="TidePlayer.Client"/>.</summary>
public interface ITideAudience
{
    void TellAll(Action<ITideClient> call);

    /// <summary>All who see what is there, the player itself included.</summary>
    void TellAround(TidePlayer player, Action<ITideClient> call);
}

/// <summary>
/// What belongs to players wherever they are: money, fish, boats, cards and records. Knows nothing about places, so that
/// with several servers one of them can keep it for all.
/// </summary>
public sealed class TideLedger(ITideAudience audience, SplitMix random)
{
    private static readonly GameData Data = GameData.Instance;

    /// <summary>The heaviest anyone caught of each species.</summary>
    private readonly i32[] _best = new i32[Data.Species.Count];

    public void TellWallet(TidePlayer player)
    {
        var purse = player.Purse;
        player.Client.TryCall(client => client.Wallet(purse.Cents, (u8)purse.Boat, purse.Species, purse.Cooler.ToArray(), purse.Stats, purse.Boxes));
    }

    public void Use(TidePlayer player, u32 number)
    {
        var outcome = UseTable.Roll(random.NextDouble());
        player.Purse.Cents += UseTable.Outcomes[outcome].Cents;
        player.Purse.FromUse += UseTable.Outcomes[outcome].Cents;
        player.Client.TryCall(client => client.Used(number, (u8)outcome, player.Purse.FromUse));
        TellWallet(player);
    }

    /// <param name="suspicious">It counts, but nobody else hears of it.</param>
    public void Caught(TidePlayer player, FishingCast cast, bool suspicious)
    {
        var (purse, species, weight) = (player.Purse, cast.Species, cast.Weight);
        var value = FishRules.ValueOf(species, weight, purse.Effect(StatId.Market));
        var bounty = FishRules.BountyOf(species, weight);
        var first = (purse.Species & 1u << species.Id) == 0;
        purse.Species |= 1u << species.Id;
        var best = weight > purse.Best[species.Id];
        if (best) purse.Best[species.Id] = weight;
        if (species.IsReleased) purse.Cents += bounty;
        else purse.Cooler.Add(new StoredFish(species.Id, weight, value));

        var completes = first && Data.Species.All(other => other.Zone != species.Zone || (purse.Species & 1u << other.Id) != 0);
        var reward = completes ? Data.Zones[(i32)species.Zone].DexReward * 100 : 0;
        purse.Cents += reward;

        player.Client.TryCall(client => client.Caught(new CatchReport(species.Id, weight, cast.Band, species.IsReleased ? bounty : value, species.IsReleased,
            reward, first, best, cast.Frenzy)));
        TellWallet(player);
        if (suspicious) return;
        if (cast.Band != WeightBand.Normal || species.Rarity >= 2) Tell(NewsKind.Catch);
        if (weight > _best[species.Id])
        {
            if (_best[species.Id] > 0 && cast.Band != WeightBand.Normal) Tell(NewsKind.Best);
            _best[species.Id] = weight;
        }

        if (completes) audience.TellAll(client => client.News(NewsKind.Collection, player.Name, -1, 0, WeightBand.Normal, (i32)species.Zone));

        void Tell(NewsKind kind) => audience.TellAll(client => client.News(kind, player.Name, species.Id, weight, cast.Band, (i32)species.Zone));
    }

    /// <summary>Empties the cooler.</summary>
    /// <returns>False if there was nothing in it.</returns>
    public bool Sell(TidePlayer player)
    {
        var purse = player.Purse;
        if (purse.Cooler.Count == 0) return false;
        var (count, cents) = (purse.Cooler.Count, purse.Cooler.Sum(fish => fish.Cents));
        purse.Cooler.Clear();
        purse.Cents += cents;
        player.Client.TryCall(client => client.Sold(count, cents));
        TellWallet(player);
        return true;
    }

    public Refusal? BuyBoat(TidePlayer player, i32 level)
    {
        var purse = player.Purse;
        if (level <= 0 || level >= Data.Boats.Count) return Refusal.BadInput;
        if (level <= purse.Boat) return Refusal.AlreadyOwned;
        if (level != purse.Boat + 1) return Refusal.NeedsBoat;
        if (purse.Cents < Data.Boats[level].Price * 100) return Refusal.NoMoney;
        purse.Cents -= Data.Boats[level].Price * 100;
        purse.Boat = level;
        TellWallet(player);
        audience.TellAll(client => client.News(NewsKind.Boat, player.Name, -1, 0, WeightBand.Normal, level));
        return null;
    }

    public Refusal? OpenBox(TidePlayer player, i32 tier)
    {
        var purse = player.Purse;
        if (tier < 0 || tier >= Data.Boxes.Count) return Refusal.BadInput;
        var (box, count) = (Data.Boxes[tier], purse.Boxes[tier]);
        if (purse.Cards is not null) return Refusal.BadState;
        if (purse.Boat < box.BoatLevel) return Refusal.NeedsBoat;
        if (count.Bought >= box.MaxBought) return Refusal.SoldOut;
        var price = FishRules.PriceOf(box, count.Bought);
        if (purse.Cents < price) return Refusal.NoMoney;

        var rarities = DrawRarities(box, count);
        var best = rarities.Max();
        // Three different stats.
        var stats = Enumerable.Range(0, FishRules.StatCount).ToArray();
        for (var i = 0; i < 3; i++)
        {
            var other = i + random.Below(stats.Length - i);
            (stats[i], stats[other]) = (stats[other], stats[i]);
        }

        purse.Cents -= price;
        purse.Boxes[tier] = new BoxCount(count.Bought + 1, best >= 2 ? 0 : count.SinceEpic + 1, best >= 3 ? 0 : count.SinceLegendary + 1);
        purse.Cards = [.. rarities.Select((rarity, i) => new Card((StatId)stats[i], (u8)rarity,
            FishRules.BoostOf(Data.Rarities[rarity], random.NextDouble())))];
        player.Client.TryCall(client => client.Cards((u8)tier, purse.Cards));
        TellWallet(player);
        if (best == 3) audience.TellAll(client => client.News(NewsKind.LegendaryCard, player.Name, -1, 0, WeightBand.Normal, tier));
        return null;
    }

    private i32[] DrawRarities(BoxTier box, BoxCount count)
    {
        var odds = FishRules.OddsOf(box, count.SinceEpic, count.SinceLegendary);
        var rarities = new i32[3];
        foreach (ref var rarity in rarities.AsSpan())
        {
            var drawn = random.NextDouble();
            rarity = drawn < odds.Legendary ? 3 : drawn < odds.Legendary + odds.Epic ? 2
                : drawn < odds.Legendary + odds.Epic + odds.Rare ? 1 : 0;
        }

        var best = rarities.Max();
        if (best < 2 && count.SinceEpic + 1 >= box.EpicPity) rarities[0] = 2;
        if (best < 3 && count.SinceLegendary + 1 >= box.LegendaryPity) rarities[0] = 3;
        // The first box has something better than common.
        if (count.Bought == 0 && rarities.Max() < 1) rarities[0] = 1;
        var other = random.Below(3);
        (rarities[0], rarities[other]) = (rarities[other], rarities[0]);
        return rarities;
    }

    public Refusal? Pick(TidePlayer player, i32 index)
    {
        if (player.Purse.Cards is not { } cards) return Refusal.BadState;
        if (index < 0 || index >= cards.Length) return Refusal.BadInput;
        var card = cards[index];
        player.Purse.Stats[(i32)card.Stat] += card.Boost;
        player.Purse.Cards = null;
        player.Client.TryCall(client => client.Picked(card));
        TellWallet(player);
        return null;
    }
}
