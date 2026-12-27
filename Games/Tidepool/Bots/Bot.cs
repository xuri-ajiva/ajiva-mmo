using System.Diagnostics;
using System.Numerics;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Systems;

namespace Tidepool.Bots;

/// <summary>What a bot does all day. The first three are those of the MMO server challenge, with the same shares.</summary>
public enum Role
{
    /// <summary>Goes from place to place all over the coast.</summary>
    Wanderer,

    /// <summary>Is where the hotspot is.</summary>
    Chaser,

    /// <summary>Stays about where it is.</summary>
    Stander,

    /// <summary>Plays the game: fishes from the beach and lands what it hooks.</summary>
    Angler,
}

/// <summary>What the bots of a process share.</summary>
public sealed record BotWorld(Tally Tally, TickSchedule Ticks, IReadOnlyList<Route> Waypoints)
{
    /// <summary>To the hotspot everyone was told of last; null until it is worked out.</summary>
    public volatile Route? Hotspot;
}

/// <summary>
/// A player without a screen. All of it runs on the thread that polls its connection. It knows where it is without being
/// told: it moves by the rules, and checks what the server says against that.
/// </summary>
public sealed class Bot(BotWorld world, LinkClient client, Role role, i32 seed, Observer? observer)
{
    private const f32 Arrived = 6;

    private readonly Random _random = new(seed);
    private readonly Course _course = new(TerrainMap.Tidepool);

    /// <summary>When it asked for each direction that the server hasn't answered to.</summary>
    private readonly Dictionary<u32, i64> _steers = [];

    private ITidePlayer? _server;

    // What it asked for last.
    private Vector2 _wanted;
    private u32 _useNumber;

    private i64 _usedAt, _nextUse;
    private u64 _pauseUntil, _boardedAt, _nextPlan, _nextLook;

    private Route? _route, _hotspot;
    private Vector2? _target;
    private bool _isThere;

    private Fight? _fight;
    private FightPlayer? _hands;
    private u64 _endFightAt;
    private i32 _ticksOfFight;
    private bool _isFishing;

    public u32 Id { get; private set; }
    public Vector2 At => _course.At;
    public Craft Craft => _course.Craft;
    public Observer? Observer => observer;
    public LinkClient Client => client;
    public bool IsPlaying => Id != 0 && client.IsConnected;

    // ---- what the server says

    public void Welcome(u32 id, Vector2 at)
    {
        Id = id;
        _course.Start(Now(), at);
        _nextUse = Stopwatch.GetTimestamp() + _random.NextInt64(Stopwatch.Frequency);
        _nextLook = _course.Tick + (u64)_random.Next(40, 80);
        _boardedAt = 0;
    }

    public void Steered(u64 tick, u32 number, Vector2 at, Craft craft)
    {
        if (_steers.Remove(number, out var sent)) world.Tally.Steered(Stopwatch.GetElapsedTime(sent));
        foreach (var old in _steers.Keys)
            if (old < number) _steers.Remove(old);
        var before = (Craft, _course.Number, _course.Direction);
        if (!_course.Steered(tick, number, at, craft))
            world.Tally.WasWrong($"bot {Id} at {at} in tick {tick}, {before.Craft} to {craft}, steer {before.Number} to {number}, {before.Direction} to {_course.Direction}");
        _boardedAt = 0;
    }

    public void Used(u32 number)
    {
        if (number == _useNumber) world.Tally.Used(Stopwatch.GetElapsedTime(_usedAt));
    }

    public void Bites() => _server!.Hook();

    public void Hooked(u32 fightSeed, FightRules rules)
    {
        (_fight, _hands) = (new Fight(fightSeed, rules), new FightPlayer());
        while (_fight.Step(_hands.Hold(_fight)) is null) { }
        _ticksOfFight = _fight.Tick;
        _endFightAt = Now() + (u64)(_ticksOfFight * TideWorld.TickRate / Fight.TickRate);
    }

    public void FishingEnded(bool caught)
    {
        (_isFishing, _fight) = (false, null);
        _pauseUntil = Now() + (u64)_random.Next(10, 60);
        if (caught) world.Tally.Caught();
    }

    public void Refused(TideAction action, Refusal why)
    {
        // Its catch has to go; whoever is too far from a fish house goes there next.
        if (action == TideAction.Cast) (_isFishing, _pauseUntil) = (false, Now() + 100);
        if (action != TideAction.Cast) world.Tally.WasRefused();
    }

    // ---- what it does

    private u64 Now() => world.Ticks.TickAt(Stopwatch.GetTimestamp());

    /// <param name="spot">Of the hotspot.</param>
    /// <param name="everyone">For observers to look for.</param>
    public void Act(Vector2 spot, IReadOnlyList<Bot?> everyone)
    {
        _server ??= client.GetProxy<ITidePlayer>();
        // At any time, so that some have to wait for the server's next tick longer than others.
        if (Stopwatch.GetTimestamp() >= _nextUse)
        {
            _usedAt = Stopwatch.GetTimestamp();
            _nextUse = _usedAt + (i64)((1.05 + _random.NextDouble() * 0.1) * Stopwatch.Frequency);
            _server.Use(++_useNumber);
        }

        var now = Now();
        if (now <= _course.Tick) return;
        _course.MoveTo(now);
        if (observer is not null && now >= _nextLook)
        {
            _nextLook = now + 100;
            Look(observer.Look(), everyone);
        }

        if (now < _pauseUntil || _boardedAt != 0 && now < _boardedAt + 20) return;
        switch (role)
        {
            case Role.Wanderer:
                Wander(now);
                break;
            case Role.Chaser:
                Chase(now, spot);
                break;
            case Role.Stander:
                if (_target is null && _random.NextDouble() < 0.002) _target = Around(At, 30, 150);
                if (_target is not null && GoTo(_target.Value)) (_target, _pauseUntil) = (null, now + (u64)_random.Next(100));
                break;
            case Role.Angler:
                GoFishing(now);
                break;
        }
    }

    private void Wander(u64 now)
    {
        if (_route is null)
        {
            _route = world.Waypoints[_random.Next(world.Waypoints.Count)];
            _nextPlan = 0;
        }

        if (!Follow(_route, now)) return;
        Steer(Vector2.Zero);
        (_route, _pauseUntil) = (null, now + (u64)_random.Next(100));
    }

    private void Chase(u64 now, Vector2 spot)
    {
        if (world.Hotspot is not { } hotspot) return;
        if (_hotspot != hotspot) (_hotspot, _target, _isThere, _nextPlan) = (hotspot, null, false, 0);
        if (_isThere) return;
        if (_target is null)
        {
            if (!Follow(hotspot, now)) return;
            _target = At;
            for (var i = 0; i < 8; i++)
            {
                var place = Around(spot, 0, 1.5f * HotspotPath.Radius);
                if (!Route.IsClear(At, place, Craft)) continue;
                _target = place;
                break;
            }
        }

        _isThere = GoTo(_target.Value);
    }

    private void GoFishing(u64 now)
    {
        if (_fight is not null)
        {
            if (now < _endFightAt) return;
            _fight = null;
            _server!.EndFight([.. _hands!.Toggles]);
            return;
        }

        if (_isFishing) return;
        // Straight out from the beach where it started.
        _isFishing = true;
        _server!.Cast(new Vector2((f32)Coast.XAt(At.Y) + 3, At.Y));
    }

    /// <returns>Whether it is there.</returns>
    private bool Follow(Route route, u64 now)
    {
        if (_target is { } head && now < _nextPlan && Vector2.Distance(head, At) > Arrived)
        {
            Steer(head - At);
            return false;
        }

        var leg = route.Next(At, Craft);
        (_target, _nextPlan) = (leg.Head, now + 100);
        if (leg.Board is { } craft)
        {
            Steer(Vector2.Zero);
            _boardedAt = now;
            _server!.Board(craft);
            return false;
        }

        if (leg.Head is null) return true;
        Steer(leg.Head.Value - At);
        return false;
    }

    /// <returns>Whether it is there, or can't get any nearer.</returns>
    private bool GoTo(Vector2 place)
    {
        var isStuck = _course.Direction != Vector2.Zero && _wanted == _course.Direction && TerrainMap.Tidepool.Move(At, _course.Direction, Craft) == At;
        var isThere = isStuck || Vector2.Distance(place, At) < Arrived;
        Steer(isThere ? Vector2.Zero : place - At);
        return isThere;
    }

    /// <summary>Tells the server only if it is really another direction.</summary>
    private void Steer(Vector2 direction)
    {
        direction = TerrainMap.Unit(direction);
        if (direction == _wanted || direction != Vector2.Zero && Vector2.Dot(direction, _wanted) > 0.995f) return;
        _wanted = direction;
        var number = _course.Steer(direction, _course.Tick);
        _steers[number] = Stopwatch.GetTimestamp();
        _server!.Steer(number, direction);
    }

    private Vector2 Around(Vector2 middle, f32 from, f32 to)
    {
        var (sin, cos) = MathF.SinCos(_random.NextSingle() * MathF.Tau);
        var distance = from + MathF.Sqrt(_random.NextSingle()) * (to - from);
        return Vector2.Clamp(middle + new Vector2(cos, sin) * distance, new Vector2(50), new Vector2(TideWorld.Size - 50));
    }

    /// <summary>It should see all in its range; those near its end may just have come or gone.</summary>
    private void Look(Dictionary<u32, Vector2> seen, IReadOnlyList<Bot?> everyone)
    {
        // Of two that near each other, in the ticks until even far chunks were sent and arrived.
        const f32 margin = 2 * TideWorld.Step * (TideWorld.FarInterval + 2);
        foreach (var other in everyone)
        {
            if (other is null || other == this || !other.IsPlaying || !other._course.IsSure || Vector2.Distance(other.At, At) > TideWorld.ViewRange - margin) continue;
            world.Tally.LookedFor(seen.TryGetValue(other.Id, out var there) ? Vector2.Distance(there, other.At) : null);
        }
    }
}
