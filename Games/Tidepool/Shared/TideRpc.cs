using System.Numerics;
using Engine.Common.Core.Networking.Rpc;

namespace Tidepool;

/// <summary>What players do. Implemented by the game servers. Places are in the units of <see cref="TideWorld"/>.</summary>
[RpcSystem("tide.player", 1)]
public interface ITidePlayer : IRpcSystem
{
    /// <summary>Takes part from now on. Everything else is ignored before.</summary>
    /// <param name="name">Without a usable one the server makes one up.</param>
    void Enter(string name);

    /// <summary>Goes this way until told otherwise; zero stops.</summary>
    /// <param name="number">Counts up, for <see cref="ITideClient.Steered"/>.</param>
    /// <param name="direction">Of any length. The player moves along its <see cref="TerrainMap.Unit"/>, also if it is one already.</param>
    void Steer(u32 number, Vector2 direction);

    /// <summary>Into another boat or ashore, where the map allows both.</summary>
    void Board(Craft craft);

    /// <summary>Looks into the crab trap, once a second.</summary>
    void Use(u32 number);

    void Cast(Vector2 at);
    void Hook();

    /// <summary>The fight is over; the server plays it again.</summary>
    /// <param name="toggles">See <see cref="Fight.Replay"/>.</param>
    void EndFight(ReadOnlySpan<u16> toggles);

    void Sell();
    void BuyBoat(u8 level);
    void OpenBox(u8 tier);

    /// <summary>Takes one of the three cards of the open box.</summary>
    void Pick(u8 card);

    /// <summary>To all who see the player.</summary>
    void Say(string text);

    /// <summary>Asks for names of others (<see cref="Angler.Id"/>).</summary>
    void WhoAre(ReadOnlySpan<u32> ids);
}

/// <summary>Implemented by the clients.</summary>
[RpcSystem("tide.client", 1)]
public interface ITideClient : IRpcSystem
{
    void Welcome(u32 you, string name, Vector2 at);

    /// <summary>
    /// The newest direction the server heard of applies from this tick on, or the player is in another craft from then on.
    /// </summary>
    /// <param name="at">Where the player was at the start of <paramref name="tick"/>, before it moved in it.</param>
    void Steered(u64 tick, u32 number, Vector2 at, Craft craft);

    /// <param name="outcome">Of <see cref="UseTable.Outcomes"/>.</param>
    /// <param name="total">All the player ever got this way, in cents.</param>
    void Used(u32 number, u8 outcome, i64 total);

    void Refused(TideAction action, Refusal why);

    /// <summary>The hotspot is here from now on.</summary>
    void Hotspot(u64 tick, Vector2 at);

    void CastOut(Vector2 at, Zone zone, bool frenzy);
    void Nibble();

    /// <summary>Hook it within this time.</summary>
    void Bite(i32 milliseconds);

    void Hooked(u32 seed, FightRules rules);

    /// <param name="species">What it was, or -1 if nothing had bitten yet.</param>
    void Lost(LostReason reason, i32 species, WeightBand band);

    void Caught(CatchReport report);

    /// <summary>What the player has, whenever that changed.</summary>
    /// <param name="cooler">The fish in it.</param>
    /// <param name="stats">The sum of the cards for each <see cref="StatId"/>.</param>
    /// <param name="boxes">For each tier.</param>
    void Wallet(i64 cents, u8 boat, u32 species, ReadOnlySpan<StoredFish> cooler, ReadOnlySpan<f64> stats, ReadOnlySpan<BoxCount> boxes);

    void Sold(i32 fish, i64 cents);

    /// <summary>The player chooses one with <see cref="ITidePlayer.Pick"/>.</summary>
    void Cards(u8 tier, ReadOnlySpan<Card> cards);

    void Picked(Card card);

    /// <summary>Something everyone hears of.</summary>
    /// <param name="who">Empty if nobody did it.</param>
    /// <param name="detail">A zone, boat or box tier, by the kind.</param>
    void News(NewsKind kind, string who, i32 species, i32 weight, WeightBand band, i32 detail);

    /// <summary>Where frenzies are, and how many players in each of <see cref="Overview.Cells"/> x as many squares.</summary>
    void Map(u64 tick, ReadOnlySpan<Frenzy> frenzies, ReadOnlySpan<u8> players);

    void Said(u32 who, string text);
    void Names(ReadOnlySpan<u32> ids, string[] names);
}

public enum TideAction : u8
{
    Board,
    Use,
    Cast,
    Hook,
    EndFight,
    Sell,
    BuyBoat,
    OpenBox,
    Pick,
    Say,
}

public enum Refusal : u8
{
    /// <summary>Not now, such as casting while moving.</summary>
    BadState,
    BadInput,
    TooSoon,

    /// <summary>The craft can't be here.</summary>
    WrongPlace,

    /// <summary>The player doesn't have that boat, or needs a better one.</summary>
    NeedsBoat,
    CoolerFull,
    TooFar,
    NoWater,
    NotInTown,
    NothingToSell,
    AlreadyOwned,
    NoMoney,
    SoldOut,
}

public enum LostReason : u8
{
    /// <summary>Pulled before anything bit.</summary>
    Spooked,

    /// <summary>Hooked too late.</summary>
    Missed,
    Moved,

    /// <summary>Nobody hooked it.</summary>
    SpatOut,
    Escaped,

    /// <summary>The fight didn't take the time it should have.</summary>
    WrongTime,
}

public enum NewsKind : u8
{
    Catch,
    Best,
    Collection,
    Boat,
    LegendaryCard,
    Frenzy,
}

/// <param name="Weight">In hundredths of a pound.</param>
/// <param name="Cents">Its price now, or the bounty if <paramref name="Released"/>.</param>
/// <param name="Reward">For the last missing species of a zone, in cents.</param>
/// <param name="First">Of its species, for this player.</param>
/// <param name="Best">The player's heaviest of the species.</param>
public readonly record struct CatchReport(i32 Species, i32 Weight, WeightBand Band, i64 Cents, bool Released, i64 Reward, bool First,
    bool Best, bool Frenzy);

public readonly record struct StoredFish(i32 Species, i32 Weight, i64 Cents);

/// <summary>What a player's next box of a tier depends on.</summary>
public readonly record struct BoxCount(i32 Bought, i32 SinceEpic, i32 SinceLegendary);

public readonly record struct Card(StatId Stat, u8 Rarity, f64 Boost);

/// <param name="Until">The tick it ends in.</param>
public readonly record struct Frenzy(Zone Zone, Vector2 At, f32 Radius, u64 Until);

/// <summary>The minimap's grid.</summary>
public static class Overview
{
    public const i32 Cells = 32;

    public static i32 CellOf(Vector2 at) => Index(at.Y) * Cells + Index(at.X);

    private static i32 Index(f32 at) => Math.Clamp((i32)(at / (TideWorld.Size / Cells)), 0, Cells - 1);
}
