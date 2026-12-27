using System.Numerics;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Ecs;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics.Metrics;
using Engine.Server.GameServer;
using Engine.Server.Core;
using Tidepool.Server;
using Xunit;

namespace Tidepool.Tests;

/// <summary>The rules on a server, with a player that notes what it is told.</summary>
public sealed class TideTests : ITideAudience
{
    private readonly NServerEcs _world;
    private readonly TideWater _water;
    private readonly FakeClient _client = new();
    private readonly TidePlayer _player;
    private u64 _tick;

    public TideTests()
    {
        _world = new NServerEcs(new ServerMetrics(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
        _world.Reset(new SpacialGridInfo(new ChunkCoord(8, 8, 8, 1)));
        var random = new SplitMix(3);
        _water = new TideWater(_world, this, new TideLedger(this, random), seed: 42, random);
        _player = _water.Join(_client, "Ann");
    }

    void ITideAudience.TellAll(Action<ITideClient> call) => call(_client);
    void ITideAudience.TellAround(TidePlayer player, Action<ITideClient> call) => call(_client);

    private void Run(i32 ticks)
    {
        for (var i = 0; i < ticks; i++) _water.Tick(_tick++);
    }

    private void PutAt(Vector2 at) => _player.At = at;
    private void PutInTown() => PutAt(Coast.HouseOf(4) + new Vector2(-10, 0));

    private void PutOnDock()
    {
        var dock = Coast.DockOf(4);
        PutAt(new Vector2((f32)(dock.MinX + dock.MaxX) / 2, (f32)(dock.MinY + dock.MaxY) / 2));
    }

    [Fact]
    public void Players_start_on_the_beach_and_hear_who_they_are()
    {
        Assert.Equal("Ann", _client.Name);
        Assert.True(TerrainMap.Tidepool.Allows(_client.At, Craft.Foot));
        Assert.InRange(Coast.XAt(_client.At.Y) - _client.At.X, 0, 100);
        Assert.Equal(_water.Hotspot, _client.HotspotAt);
    }

    [Fact]
    public void Entities_go_where_their_players_do()
    {
        PutAt(new Vector2(400, 5000));
        _water.Steer(_player, 7, new Vector2(0, 3));
        Run(10);
        Assert.Equal((7u, new Vector2(400, 5000)), (_client.SteeredNumber, _client.SteeredAt));
        Assert.Equal(new Vector2(400, 5050), _player.At);
        Assert.Equal(_player.At, TideWorld.FromWorld(_world.Position.Get(_player.Entity).Value));
        Assert.Equal(new Vector3(0, 0, 25), _world.Velocity.Get(_player.Entity).Linear);
        _water.Steer(_player, 8, Vector2.Zero);
        Run(1);
        Assert.Equal(Vector3.Zero, _world.Velocity.Get(_player.Entity).Linear);
        Assert.Equal(new Vector2(400, 5050), _player.At);
    }

    [Fact]
    public void Boats_are_boarded_at_docks_and_only_if_owned()
    {
        PutInTown();
        Assert.Equal(Refusal.WrongPlace, _water.Board(_player, Craft.Skiff));
        PutOnDock();
        Assert.Equal(Refusal.NeedsBoat, _water.Board(_player, Craft.BayBoat));
        Assert.Null(_water.Board(_player, Craft.Skiff));
        Assert.Null(_water.Board(_player, Craft.Foot));
        _player.Purse.Boat = 1;
        Assert.Null(_water.Board(_player, Craft.BayBoat));
        Assert.Equal(Refusal.NeedsBoat, _water.Board(_player, Craft.OffshoreBoat));
        Assert.Equal(Craft.BayBoat, ((DenseStore<Angler>)_world.Store<Angler>()).Get(_player.Entity).Craft);
    }

    [Fact]
    public void Traps_can_be_checked_once_a_second()
    {
        Run(1);
        Assert.Null(_water.Use(_player, 1));
        Run(19);
        Assert.Equal(Refusal.TooSoon, _water.Use(_player, 2));
        Run(1);
        Assert.Null(_water.Use(_player, 3));
        Assert.Equal(2, _client.Uses);
        Assert.Equal(_player.Purse.FromUse, _player.Purse.Cents);
    }

    [Fact]
    public void A_fish_is_cast_for_hooked_fought_and_sold()
    {
        var caught = 0;
        for (var i = 0; i < 30 && caught == 0; i++)
        {
            CastFromPier();
            for (var wait = 0; wait < 800 && _client.BiteWindow == 0; wait++) Run(1);
            Assert.Null(_water.Hook(_player));
            var (toggles, landed, ticks) = Play(_client.Seed, _client.Rules);
            Run(ticks / 3);
            Assert.Null(_water.EndFight(_player, toggles));
            Assert.Null(_player.Cast);
            if (!landed) continue;
            Assert.NotNull(_client.Catch);
            caught += _client.Catch.Value.Released ? 0 : 1;
        }

        Assert.Equal(1, caught);
        Assert.Equal(_client.Catch!.Value.Weight, Assert.Single(_player.Purse.Cooler).Weight);
        Assert.Equal(Refusal.NotInTown, _water.Sell(_player));
        PutInTown();
        var before = _player.Purse.Cents;
        Assert.Null(_water.Sell(_player));
        Assert.Equal(before + _client.Catch.Value.Cents, _player.Purse.Cents);
        Assert.Equal(Refusal.NothingToSell, _water.Sell(_player));
    }

    [Fact]
    public void A_fight_that_took_no_time_is_lost()
    {
        CastFromPier();
        for (var wait = 0; wait < 800 && _client.BiteWindow == 0; wait++) Run(1);
        Assert.Null(_water.Hook(_player));
        Assert.Null(_water.EndFight(_player, Play(_client.Seed, _client.Rules).Toggles));
        Assert.Equal(LostReason.WrongTime, _client.LostFor);
        Assert.Empty(_player.Purse.Cooler);
    }

    [Fact]
    public void Bad_casts_are_refused_and_moving_ends_a_good_one()
    {
        CastFromPier();
        Assert.Equal(Refusal.BadState, _water.Cast(_player, _player.At));
        _water.Steer(_player, 1, Vector2.UnitX);
        Assert.Equal((LostReason.Moved, -1), (_client.LostFor, _client.LostSpecies));
        Assert.Equal(Refusal.BadState, _water.Cast(_player, _player.At + new Vector2(20, 0)));
        _water.Steer(_player, 2, Vector2.Zero);
        Assert.Equal(Refusal.TooFar, _water.Cast(_player, _player.At + new Vector2(0, 90)));
        Assert.Equal(Refusal.TooFar, _water.Cast(_player, new Vector2(f32.NaN, 0)));
        Assert.Equal(Refusal.NoWater, _water.Cast(_player, _player.At));
        PutAt(new Vector2(3000, 5000));
        Assert.Equal(Refusal.NeedsBoat, _water.Cast(_player, new Vector2(3010, 5000)));
    }

    [Fact]
    public void A_boat_and_a_card_are_bought()
    {
        PutInTown();
        Assert.Equal(Refusal.NoMoney, _water.BuyBoat(_player, 1));
        _player.Purse.Cents = 200_00;
        Assert.Equal(Refusal.NeedsBoat, _water.BuyBoat(_player, 2));
        Assert.Null(_water.BuyBoat(_player, 1));
        Assert.Equal((100_00, 1), (_player.Purse.Cents, _player.Purse.Boat));
        Assert.Null(_water.OpenBox(_player, 0));
        Assert.Equal(90_00, _player.Purse.Cents);
        Assert.Equal(Refusal.BadState, _water.OpenBox(_player, 0));
        var cards = _client.LastCards;
        Assert.Equal(3, cards.Select(card => card.Stat).Distinct().Count());
        Assert.Contains(cards, card => card.Rarity >= 1);
        Assert.Null(_water.Pick(_player, 2));
        Assert.Equal(cards[2].Boost, _player.Purse.Stats[(i32)cards[2].Stat]);
        Assert.Equal(Refusal.BadState, _water.Pick(_player, 0));
    }

    [Fact]
    public void The_hotspot_jumps_after_a_minute()
    {
        Run(1);
        var first = _client.HotspotAt;
        Run(HotspotPath.Ticks);
        Assert.NotEqual(first, _client.HotspotAt);
        Assert.Equal(new HotspotPath(42, TerrainMap.Tidepool).At, first);
    }

    private void CastFromPier()
    {
        _client.Forget();
        var pier = Coast.Pier(9);
        PutAt(new Vector2((f32)pier.MaxX - 10, (f32)(pier.MinY + pier.MaxY) / 2));
        Assert.Null(_water.Cast(_player, _player.At + new Vector2(30, 0)));
    }

    /// <summary>Holds the button while the fish is above the middle of the bar, where that will be soon.</summary>
    private static (u16[] Toggles, bool Landed, i32 Ticks) Play(u32 seed, FightRules rules)
    {
        var player = new FightPlayer();
        var fight = new Fight(seed, rules);
        while (true)
            if (fight.Step(player.Hold(fight)) is { } landed) return ([.. player.Toggles], landed, fight.Tick);
    }

    private sealed class FakeClient : ITideClient
    {
        public string Name = "";
        public Vector2 At, HotspotAt, SteeredAt;
        public u32 SteeredNumber, Seed;
        public i32 Uses, BiteWindow, LostSpecies;
        public FightRules Rules;
        public LostReason? LostFor;
        public CatchReport? Catch;
        public Card[] LastCards = [];

        public void Forget() => (BiteWindow, LostFor, Catch) = (0, null, null);

        public void Welcome(u32 you, string name, Vector2 at) => (Name, At) = (name, at);
        public void Steered(u64 tick, u32 number, Vector2 at, Craft craft) => (SteeredNumber, SteeredAt) = (number, at);
        public void Used(u32 number, u8 outcome, i64 total) => Uses++;
        public void Refused(TideAction action, Refusal why) { }
        public void Hotspot(u64 tick, Vector2 at) => HotspotAt = at;
        public void CastOut(Vector2 at, Zone zone, bool frenzy) { }
        public void Nibble() { }
        public void Bite(i32 milliseconds) => BiteWindow = milliseconds;
        public void Hooked(u32 seed, FightRules rules) => (Seed, Rules) = (seed, rules);
        public void Lost(LostReason reason, i32 species, WeightBand band) => (LostFor, LostSpecies) = (reason, species);
        public void Caught(CatchReport report) => Catch = report;

        public void Wallet(i64 cents, u8 boat, u32 species, ReadOnlySpan<StoredFish> cooler, ReadOnlySpan<f64> stats,
            ReadOnlySpan<BoxCount> boxes) { }

        public void Sold(i32 fish, i64 cents) { }
        public void Cards(u8 tier, ReadOnlySpan<Card> cards) => LastCards = cards.ToArray();
        public void Picked(Card card) { }
        public void News(NewsKind kind, string who, i32 species, i32 weight, WeightBand band, i32 detail) { }
        public void Map(u64 tick, ReadOnlySpan<Frenzy> frenzies, ReadOnlySpan<u8> players) { }
        public void Said(u32 who, string text) { }
        public void Names(ReadOnlySpan<u32> ids, string[] names) { }
    }
}
