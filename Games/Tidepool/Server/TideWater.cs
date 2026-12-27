using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Server.GameServer;

namespace Tidepool.Server;

/// <summary>
/// What happens at places: players going about, lines in the water, how much fish there is, and frenzies. Call it with
/// the world's lock held.
/// </summary>
/// <remarks>
/// Players move here, by the rules' own units, and their entities follow. An entity's velocity changes only when its player
/// turns, stops or slides along a shore.
/// </remarks>
public sealed class TideWater
{
    private const i32 StockCells = 100, OverviewInterval = 100, SayInterval = 40, MaxSaid = 120;
    private const f32 StockCell = TideWorld.Size / StockCells;

    /// <summary>In units; coordinates have about a thousandth.</summary>
    private const f32 SameStep = 0.003f;

    private static readonly GameData Data = GameData.Instance;

    private readonly NServerEcs _world;
    private readonly DenseStore<Angler> _anglers;
    private readonly ITideAudience _audience;
    private readonly TideLedger _ledger;
    private readonly SplitMix _random;
    private readonly TerrainMap _map = TerrainMap.Tidepool;
    private readonly HotspotPath _hotspot;
    private readonly ZoneFrenzyPath[] _paths;
    private readonly List<TidePlayer> _players = [];
    private readonly f32[] _stock = new f32[StockCells * StockCells];
    private readonly u8[] _overview = new u8[Overview.Cells * Overview.Cells];
    private Frenzy[] _frenzies = [];
    private u32 _lastId;

    /// <summary>The next tick to run, or the running one.</summary>
    private u64 _tick;

    /// <param name="seed">Of the world: the same on all its servers, so that they have the same frenzies.</param>
    /// <param name="random">For what only this server has to know.</param>
    public TideWater(NServerEcs world, ITideAudience audience, TideLedger ledger, u64 seed, SplitMix random)
    {
        (_world, _audience, _ledger, _random) = (world, audience, ledger, random);
        _anglers = (DenseStore<Angler>)world.Store<Angler>();
        _hotspot = new HotspotPath(seed, _map);
        _paths = [new ZoneFrenzyPath(seed, Zone.Nearshore), new ZoneFrenzyPath(seed, Zone.Offshore)];
        Array.Fill(_stock, 1);
    }

    public IReadOnlyList<TidePlayer> Players => _players;
    public Vector2 Hotspot => _hotspot.At;

    // ---- coming and going

    /// <summary>A new player, on foot somewhere on the beach.</summary>
    public TidePlayer Join(ITideClient client, string name)
    {
        var at = PickStart();
        var place = TideWorld.ToWorld(at);
        var entity = _world.CreateEntity(_world.GroupAt(place));
        var id = ++_lastId;
        _world.Position.Set(entity, new Position(place));
        _world.Velocity.Set(entity, new Velocity());
        _anglers.Set(entity, new Angler { Id = id });
        _world.Place(entity);
        var player = new TidePlayer(id, CleanName(name, id), client, entity, at);
        _players.Add(player);
        client.TryCall(to => to.Welcome(id, player.Name, at));
        client.TryCall(to => to.Hotspot(_tick, _hotspot.At));
        _ledger.TellWallet(player);
        client.TryCall(to => to.Map(_tick, _frenzies, _overview));
        return player;
    }

    /// <summary>Its entity is the caller's to delete.</summary>
    public void Leave(TidePlayer player) => _players.Remove(player);

    private Vector2 PickStart()
    {
        while (true)
        {
            var y = 200 + _random.NextDouble() * 9600;
            var at = new Vector2((f32)(Coast.XAt(y) - 10 - _random.NextDouble() * 60), (f32)y);
            if (_map.Allows(at, Craft.Foot)) return at;
        }
    }

    private static string CleanName(string name, u32 id)
    {
        var clean = string.Concat(name.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '_' or '-' or '.')).Trim();
        return clean.Length is > 0 and <= 16 ? clean : $"angler{id}";
    }

    // ---- what players do; these come before the tick

    public void Steer(TidePlayer player, u32 number, Vector2 direction)
    {
        player.Direction = TerrainMap.Unit(direction);
        (player.Steered, player.TellSteered) = (number, true);
        if (player.Direction != Vector2.Zero && player.Cast is not null) Lose(player, LostReason.Moved);
    }

    public Refusal? Board(TidePlayer player, Craft craft)
    {
        if (craft > Craft.OffshoreBoat) return Refusal.BadInput;
        if (!_map.Allows(player.At, craft)) return Refusal.WrongPlace;
        // The skiff is everyone's; after it come the boats in the order one buys them.
        if (LevelOf(craft) > player.Purse.Boat) return Refusal.NeedsBoat;
        if (craft == player.Craft) return null;
        if (player.Cast is not null) Lose(player, LostReason.Moved);
        player.Craft = craft;
        player.TellSteered = true;
        _anglers.Edit(player.Entity).Craft = craft;
        // Whoever comes ashore brings its catch to the fish house.
        if (craft == Craft.Foot) _ledger.Sell(player);
        return null;
    }

    public Refusal? Use(TidePlayer player, u32 number)
    {
        if (_tick < player.NextUse) return Refusal.TooSoon;
        player.NextUse = _tick + UseTable.CooldownTicks;
        _ledger.Use(player, number);
        return null;
    }

    public Refusal? Cast(TidePlayer player, Vector2 at)
    {
        if (player.Cast is not null || player.Direction != Vector2.Zero) return Refusal.BadState;
        if (player.Purse.IsCoolerFull) return Refusal.CoolerFull;
        // Written so that NaN fails.
        if (!(Vector2.Distance(at, player.At) <= GameData.CastRange)) return Refusal.TooFar;
        if (!Coast.IsInWorld(at.X, at.Y) || !Coast.IsOpenWater(at.X, at.Y)) return Refusal.NoWater;
        var zone = Coast.ZoneAt(at.X, at.Y);
        if ((i32)zone > Math.Max(LevelOf(player.Craft), 0)) return Refusal.NeedsBoat;

        var frenzy = IsFrenzy(zone, at);
        var luck = player.Purse.Effect(StatId.Luck);
        var species = FishRules.Pick(zone, luck, frenzy, _random);
        var (weight, band) = FishRules.RollWeight(species, luck, _random);
        var delay = FishRules.BiteDelay(_random.NextDouble(), player.Purse.Effect(StatId.Bite), _stock[StockAt(at)], frenzy,
            FishRules.IsOnStructure(at));
        var nibbles = new u64[_random.Below(3)];
        foreach (ref var nibble in nibbles.AsSpan()) nibble = _tick + TicksOf(delay * (0.3 + 0.55 * _random.NextDouble()));
        nibbles.Sort();
        player.Cast = new FishingCast(at, species, weight, band, frenzy, _tick + TicksOf(delay), nibbles);
        ref var angler = ref _anglers.Edit(player.Entity);
        angler.Activity = Activity.Waiting;
        angler.Bobber = at - player.At;
        player.Client.TryCall(client => client.CastOut(at, zone, frenzy));
        return null;
    }

    public Refusal? Hook(TidePlayer player)
    {
        if (player.Cast is not { Phase: not Activity.Fighting } cast) return Refusal.BadState;
        if (cast.Phase == Activity.Waiting || _tick > cast.HookUntil)
        {
            Lose(player, cast.Phase == Activity.Waiting ? LostReason.Spooked : LostReason.Missed);
            return null;
        }

        var purse = player.Purse;
        cast.Rules = FishRules.FightFor(cast.Species, FishRules.Difficulty(cast.Species, cast.Weight / 100.0), purse.Effect(StatId.Rod),
            purse.Effect(StatId.Reel), purse.Effect(StatId.Line));
        cast.Seed = (u32)(_random.Next() >> 32);
        (cast.FightStarted, cast.Ends) = (_tick, _tick + FishRules.FightTimeoutSeconds * TideWorld.TickRate);
        SetPhase(player, cast, Activity.Fighting);
        player.Client.TryCall(client => client.Hooked(cast.Seed, cast.Rules));
        return null;
    }

    public Refusal? EndFight(TidePlayer player, ReadOnlySpan<u16> toggles)
    {
        if (player.Cast is not { Phase: Activity.Fighting } cast) return Refusal.BadState;
        for (var i = 0; i < toggles.Length; i++)
            if (toggles[i] >= Fight.MaxTicks || i > 0 && toggles[i] <= toggles[i - 1]) return Refusal.BadInput;

        var (landed, ticks) = Fight.Replay(cast.Seed, cast.Rules, toggles);
        if (!FishRules.TookItsTime(ticks, (_tick - cast.FightStarted) / (f64)TideWorld.TickRate)) Lose(player, LostReason.WrongTime);
        else if (!landed) Lose(player, LostReason.Escaped);
        else
        {
            EndCast(player);
            ref var stock = ref _stock[StockAt(cast.At)];
            stock = Math.Max(stock - FishRules.StockPerCatch, FishRules.StockMin);
            _ledger.Caught(player, cast, FishRules.LooksInhuman(toggles.Length, ticks));
        }

        return null;
    }

    public Refusal? Sell(TidePlayer player) => !IsInTown(player) ? Refusal.NotInTown : _ledger.Sell(player) ? null : Refusal.NothingToSell;
    public Refusal? BuyBoat(TidePlayer player, i32 level) => IsInTown(player) ? _ledger.BuyBoat(player, level) : Refusal.NotInTown;
    public Refusal? OpenBox(TidePlayer player, i32 tier) => IsInTown(player) ? _ledger.OpenBox(player, tier) : Refusal.NotInTown;
    public Refusal? Pick(TidePlayer player, i32 card) => _ledger.Pick(player, card);

    public Refusal? Say(TidePlayer player, string text)
    {
        text = text.Trim();
        if (text.Length is 0 or > MaxSaid || text.Any(char.IsControl)) return Refusal.BadInput;
        if (_tick < player.NextSay) return Refusal.TooSoon;
        player.NextSay = _tick + SayInterval;
        _audience.TellAround(player, client => client.Said(player.Id, text));
        return null;
    }

    /// <summary>Of <see cref="GameData.Boats"/>; the skiff goes as far as one can cast from the beach, and feet have none.</summary>
    private static i32 LevelOf(Craft craft) => (i32)craft - (i32)Craft.Skiff;

    private static bool IsInTown(TidePlayer player) =>
        player.Craft == Craft.Foot && Coast.IsNearHouse(player.At, GameData.TradeRange);

    // ---- ticks

    public void Tick(u64 tick)
    {
        _tick = tick;
        UpdateFrenzies();
        foreach (var player in _players)
        {
            if (player.TellSteered)
            {
                player.TellSteered = false;
                player.Client.TryCall(client => client.Steered(tick, player.Steered, player.At, player.Craft));
            }

            if (player.Direction != Vector2.Zero || player.Step != Vector2.Zero) Move(player);
            if (player.Cast is { } cast) Tick(player, cast);
        }

        if (tick % TideWorld.TickRate == 0)
            foreach (ref var stock in _stock.AsSpan()) stock = Math.Min(stock + FishRules.StockPerSecond, 1);
        if (tick % OverviewInterval == 0) TellMap();
        _tick = tick + 1;
    }

    private void Move(TidePlayer player)
    {
        var (from, wanted) = (player.At, player.Direction * TideWorld.Step);
        player.At = _map.Move(from, player.Direction, player.Craft);
        // Rounding makes every tick a little different.
        var step = player.At - from;
        if (MathF.Abs(step.X - wanted.X) < SameStep) step.X = wanted.X;
        if (MathF.Abs(step.Y - wanted.Y) < SameStep) step.Y = wanted.Y;
        if (step != Vector2.Zero) _world.Position.Edit(player.Entity).Value = TideWorld.ToWorld(player.At);
        if (step == player.Step) return;
        player.Step = step;
        _world.Velocity.Edit(player.Entity).Linear = TideWorld.VelocityOf(step);
    }

    private void Tick(TidePlayer player, FishingCast cast)
    {
        switch (cast.Phase)
        {
            case Activity.Waiting when _tick >= cast.Bites:
                var window = FishRules.HookWindowMs(cast.Species);
                cast.HookUntil = _tick + TicksOf((window + FishRules.HookGraceMs) / 1000.0);
                cast.Ends = _tick + TicksOf((window + FishRules.BiteExtraMs) / 1000.0);
                SetPhase(player, cast, Activity.Biting);
                player.Client.TryCall(client => client.Bite(window));
                break;
            case Activity.Waiting when cast.Nibbled < cast.Nibbles.Length && _tick >= cast.Nibbles[cast.Nibbled]:
                cast.Nibbled++;
                player.Client.TryCall(client => client.Nibble());
                break;
            case Activity.Biting or Activity.Fighting when _tick > cast.Ends:
                Lose(player, cast.Phase == Activity.Biting ? LostReason.SpatOut : LostReason.WrongTime);
                break;
        }
    }

    private void SetPhase(TidePlayer player, FishingCast cast, Activity phase)
    {
        cast.Phase = phase;
        _anglers.Edit(player.Entity).Activity = phase;
    }

    private void Lose(TidePlayer player, LostReason reason)
    {
        // What was about to bite stays a secret: else one could cast until it is a good one.
        var (species, band) = player.Cast is { Phase: not Activity.Waiting } cast ? (cast.Species.Id, cast.Band) : (-1, WeightBand.Normal);
        EndCast(player);
        player.Client.TryCall(client => client.Lost(reason, species, band));
    }

    private void EndCast(TidePlayer player)
    {
        player.Cast = null;
        ref var angler = ref _anglers.Edit(player.Entity);
        (angler.Activity, angler.Bobber) = (Activity.Idle, Vector2.Zero);
    }

    private void UpdateFrenzies()
    {
        var before = _frenzies.Length;
        if (_hotspot.Seek(_tick))
        {
            var (tick, at) = (_tick, _hotspot.At);
            _audience.TellAll(client => client.Hotspot(tick, at));
            TellFrenzy(Zone.Shore);
        }

        if (_tick % TideWorld.TickRate != 0 && before > 0) return;
        List<Frenzy> now = [new(Zone.Shore, _hotspot.At, HotspotPath.Radius, (_hotspot.Period + 1) * HotspotPath.Ticks)];
        foreach (var path in _paths)
            if (path.At(_tick) is { } frenzy) now.Add(frenzy);
        foreach (var frenzy in now)
            if (before > 0 && frenzy.Zone != Zone.Shore && !_frenzies.Contains(frenzy)) TellFrenzy(frenzy.Zone);
        _frenzies = [.. now];
    }

    private void TellFrenzy(Zone zone) =>
        _audience.TellAll(client => client.News(NewsKind.Frenzy, "", -1, 0, WeightBand.Normal, (i32)zone));

    private bool IsFrenzy(Zone zone, Vector2 at) =>
        _frenzies.Any(frenzy => frenzy.Zone == zone && Vector2.Distance(frenzy.At, at) <= frenzy.Radius);

    private void TellMap()
    {
        Array.Clear(_overview);
        foreach (var player in _players)
        {
            ref var count = ref _overview[Overview.CellOf(player.At)];
            if (count < u8.MaxValue) count++;
        }

        _audience.TellAll(client => client.Map(_tick, _frenzies, _overview));
    }

    private static u64 TicksOf(f64 seconds) => (u64)Math.Ceiling(seconds * TideWorld.TickRate);

    private static i32 StockAt(Vector2 at) =>
        Math.Min((i32)(at.Y / StockCell), StockCells - 1) * StockCells + Math.Min((i32)(at.X / StockCell), StockCells - 1);
}
