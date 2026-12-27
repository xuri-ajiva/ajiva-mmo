using System.Collections.Concurrent;
using System.Numerics;

namespace Tidepool.Client;

/// <summary>Keeps what the server says until <see cref="TidePlay"/> takes it in, whichever thread it arrives on.</summary>
public sealed class TideInbox : ITideClient
{
    private readonly ConcurrentQueue<Action<TidePlay>> _heard = [];

    public void TakeIn(TidePlay play)
    {
        while (_heard.TryDequeue(out var what)) what(play);
    }

    private void Add(Action<TidePlay> what) => _heard.Enqueue(what);

    public void Welcome(u32 you, string name, Vector2 at) => Add(play => play.Start(you, name, at));
    public void Steered(u64 tick, u32 number, Vector2 at, Craft craft) => Add(play => play.Steered(tick, number, at, craft));
    public void Used(u32 number, u8 outcome, i64 total) => Add(play => play.News.Tell(TideNews.OfTrap(outcome), Tone.Good));
    public void Refused(TideAction action, Refusal why) => Add(play => play.Refused(action, why));
    public void Hotspot(u64 tick, Vector2 at) => Add(play => play.Hotspot = at);
    public void CastOut(Vector2 at, Zone zone, bool frenzy) => Add(play => play.CastOut(frenzy));
    public void Nibble() => Add(play => play.News.Tell("A nibble...", Tone.Quiet));
    public void Bite(i32 milliseconds) => Add(play => play.Bite(milliseconds));
    public void Hooked(u32 seed, FightRules rules) => Add(play => play.StartFight(seed, rules));
    public void Lost(LostReason reason, i32 species, WeightBand band) => Add(play => play.EndFishing(TideNews.OfLoss(reason, species), Tone.Bad));
    public void Caught(CatchReport report) => Add(play => play.EndFishing(TideNews.OfCatch(report), Tone.Great));

    public void Wallet(i64 cents, u8 boat, u32 species, ReadOnlySpan<StoredFish> cooler, ReadOnlySpan<f64> stats, ReadOnlySpan<BoxCount> boxes)
    {
        // The spans are only valid during the call; so in the others.
        var goods = new Goods(cents, boat, species, cooler.ToArray(), stats.ToArray(), boxes.ToArray());
        Add(play => play.Goods = goods);
    }

    public void Sold(i32 fish, i64 cents) => Add(play => play.News.Tell($"Sold {fish} fish for {TideNews.Money(cents)}", Tone.Good));

    public void Cards(u8 tier, ReadOnlySpan<Card> cards)
    {
        var all = cards.ToArray();
        Add(play => play.Cards = all);
    }

    public void Picked(Card card) => Add(play =>
    {
        play.Cards = [];
        play.News.Tell($"Took {TideNews.NameOf(card)}", Tone.Good);
    });

    public void News(NewsKind kind, string who, i32 species, i32 weight, WeightBand band, i32 detail) =>
        Add(play => play.News.Tell(TideNews.Of(kind, who, species, weight, band, detail), kind == NewsKind.Frenzy ? Tone.Good : Tone.Quiet));

    public void Map(u64 tick, ReadOnlySpan<Frenzy> frenzies, ReadOnlySpan<u8> players)
    {
        var map = new CrowdMap(frenzies.ToArray(), players.ToArray());
        Add(play => play.Map = map);
    }

    public void Said(u32 who, string text) => Add(play => play.Heard(who, text));

    public void Names(ReadOnlySpan<u32> ids, string[] names)
    {
        var all = ids.ToArray();
        Add(play => play.Learn(all, names));
    }
}
