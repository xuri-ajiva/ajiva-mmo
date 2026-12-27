using System.Diagnostics;
using System.Numerics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Game;
using Engine.Client.Core.Networking;
using Engine.Common.Core.Systems;

namespace Tidepool.Client;

/// <summary>What the player owns, as the server told it last.</summary>
/// <param name="Boat">Of <see cref="GameData.Boats"/>.</param>
/// <param name="Species">A bit for each one it ever caught.</param>
public sealed record Goods(i64 Cents, i32 Boat, u32 Species, StoredFish[] Cooler, f64[] Stats, BoxCount[] Boxes)
{
    public static readonly Goods None = new(0, 0, 0, [], new f64[FishRules.StatCount], new BoxCount[GameData.Instance.Boxes.Count]);
}

/// <param name="Players">How many are in each square; see <see cref="Overview"/>.</param>
public sealed record CrowdMap(Frenzy[] Frenzies, u8[] Players);

/// <summary>
/// The player's side of the game: moves it at once as the server will (<see cref="Course"/>), plays the fight with a fish,
/// and has what the HUD shows. The HUD draws on another thread, so it holds <see cref="Sync"/> while it reads and asks for
/// things by <see cref="Do"/>.
/// </summary>
public sealed class TidePlay(TideInbox inbox, Anglers anglers, ClientNetworkManager network, PlayerCamera camera, PlayerName name,
    MouseCapture? mouse = null) : IGameLayer
{
    /// <summary>Of the wrong part of a prediction, half is gone after this long, in seconds; one farther off than this, at once.</summary>
    private const f32 HalfLife = 0.08f, SnapDistance = 40;

    /// <summary>The camera looks at this height, in metres.</summary>
    private const f32 LookHeight = 1.5f;

    /// <summary>A turn smaller than this, as a cosine, isn't worth telling the server.</summary>
    private const f32 SameDirection = 0.9998f;

    /// <summary>How many ticks of a fight at most make up for a slow frame.</summary>
    private const i32 MaxFightTicks = 30;

    private const f64 NamesInterval = 0.5;

    private readonly System.Collections.Concurrent.ConcurrentQueue<Action<TidePlay>> _asked = [];
    private readonly Course _course = new(TerrainMap.Tidepool);
    private readonly Dictionary<u32, string> _names = [];
    private readonly Dictionary<u32, (string Text, i64 At)> _said = [];
    private readonly List<u16> _toggles = [];

    private ClientConnectionContext? _connection;
    private ITidePlayer? _server;
    private bool _enabled = true;
    private Vector2 _wanted, _offset;
    private u64 _steeredIn;
    private u32 _useNumber;
    private f64 _fightTime, _namesAt;
    private bool _held;

    public Lock Sync { get; } = new();
    public ref bool Enabled => ref _enabled;

    /// <summary>The player's number, or 0 while it takes no part.</summary>
    public u32 You { get; private set; }

    public string Name { get; private set; } = "";

    /// <summary>Where the player is shown.</summary>
    public Vector2 At { get; private set; }

    public Craft Craft => _course.Craft;
    public Goods Goods { get; internal set; } = Goods.None;

    /// <summary>Of the open box, to pick one.</summary>
    public Card[] Cards { get; internal set; } = [];

    public Vector2 Hotspot { get; internal set; }
    public CrowdMap Map { get; internal set; } = new([], new u8[Overview.Cells * Overview.Cells]);
    public TideNews News { get; } = new();
    public Activity Activity { get; private set; }

    /// <summary>When the bite is over, as a timestamp.</summary>
    public i64 BiteEnds { get; private set; }

    public Fight? Fight { get; private set; }

    public IReadOnlyList<ShownAngler> Shown { get; private set; } = [];
    public f64 Seconds { get; private set; }

    /// <summary>Whether the player holds the button that pulls. The HUD sets it.</summary>
    public bool Pulls { get; set; }

    public bool IsInTown => Craft == Craft.Foot && Coast.IsNearHouse(At, GameData.TradeRange);

    public string? NameOf(u32 id) => _names.GetValueOrDefault(id);

    public string? SaidBy(u32 id) => _said.TryGetValue(id, out var said) && Stopwatch.GetElapsedTime(said.At).TotalSeconds < 6 ? said.Text : null;

    public void Attach()
    {
        // One points at the water and at buttons; the right button turns the camera.
        mouse?.Enabled = false;
    }

    public void Detach()
    {
    }

    /// <summary>From any thread, before the next update.</summary>
    public void Do(Action<TidePlay> what) => _asked.Enqueue(what);

    public void Update(UpdateInfo info)
    {
        using var sync = Sync.EnterScope();
        Seconds = info.TotalTime;
        FindServer();
        inbox.TakeIn(this);
        while (_asked.TryDequeue(out var what))
            if (You != 0) what(this);
        if (You == 0 || network.GlobalTicks is not { } ticks)
        {
            Shown = anglers.Update(null, Vector2.Zero, Craft.Foot);
            return;
        }

        PlayFight(info.DeltaTime);
        var time = ticks.ExactTickAt(Stopwatch.GetTimestamp());
        Steer((u64)time);
        if (!_course.IsWaiting) _course.MoveTo((u64)time);
        _offset *= MathF.Pow(0.5f, info.DeltaTime / HalfLife);
        At = _course.Expected(time) + _offset;
        Shown = anglers.Update(At, _wanted, Craft);
        camera.Circled = TideWorld.ToWorld(At, LookHeight);
        AskNames();
    }

    private void FindServer()
    {
        var connection = network.IsConnected && network.GlobalTicks is not null ? network.GameServers.FirstOrDefault() : null;
        if (connection == _connection) return;
        _connection = connection;
        if (You != 0) camera.Circled = null;
        (You, _server) = (0, connection?.Client.GetProxy<ITidePlayer>());
        _server?.Enter(name.Wanted);
    }

    /// <summary>Tells the server where the keyboard wants to go, at most once a tick.</summary>
    private void Steer(u64 tick)
    {
        if (tick <= _steeredIn) return;
        // Whoever fights a fish stands.
        var wanted = Activity == Activity.Fighting ? Vector3.Zero : camera.Wanted.Direction;
        var direction = new Vector2(wanted.X, wanted.Z);
        if (direction == _wanted || direction != Vector2.Zero && Vector2.Dot(direction, _wanted) > SameDirection) return;
        (_wanted, _steeredIn) = (direction, tick);
        _server!.Steer(_course.Steer(direction, tick + 1), direction);
    }

    private void AskNames()
    {
        if (Seconds < _namesAt) return;
        _namesAt = Seconds + NamesInterval;
        u32[] unknown = [.. Shown.Select(angler => angler.Id).Where(id => !_names.ContainsKey(id)).Take(64)];
        if (unknown.Length > 0) _server!.WhoAre(unknown);
    }

    // ---- what the player does

    /// <summary>Towards a place, as far as the line goes.</summary>
    public void Cast(Vector2 at)
    {
        if (Activity != Activity.Idle) return;
        // From where the server has the player; a bit less, for the rounding.
        const f32 range = GameData.CastRange - 0.1f;
        var way = at - _course.At;
        _server!.Cast(way.Length() > range ? _course.At + TerrainMap.Unit(way) * range : at);
    }

    public void Hook()
    {
        if (Activity is Activity.Waiting or Activity.Biting) _server!.Hook();
    }

    /// <summary>Ashore, or into the best boat that is allowed here.</summary>
    public void Board()
    {
        var craft = Craft != Craft.Foot ? Craft.Foot : Craft.Skiff + (u8)Goods.Boat;
        _server!.Board(craft);
    }

    public void Use() => _server!.Use(++_useNumber);
    public void Sell() => _server!.Sell();
    public void BuyBoat(i32 level) => _server!.BuyBoat((u8)level);
    public void OpenBox(i32 tier) => _server!.OpenBox((u8)tier);
    public void Pick(i32 card) => _server!.Pick((u8)card);
    public void Say(string text) => _server!.Say(text);

    private void PlayFight(f32 seconds)
    {
        if (Fight is null) return;
        _fightTime = Math.Min(_fightTime + seconds * Fight.TickRate, MaxFightTicks);
        for (; _fightTime >= 1; _fightTime--)
        {
            if (Pulls != _held)
            {
                _held = Pulls;
                _toggles.Add((u16)Fight.Tick);
            }

            if (Fight.Step(_held) is null) continue;
            Fight = null;
            _server!.EndFight([.. _toggles]);
            return;
        }
    }

    // ---- what the server says

    internal void Start(u32 you, string called, Vector2 at)
    {
        (You, Name, At, _wanted, _offset, _steeredIn) = (you, called, at, Vector2.Zero, Vector2.Zero, 0);
        (Activity, Fight, Cards, Goods) = (Activity.Idle, null, [], Goods.None);
        _names.Clear();
        _course.Start(network.GlobalTick ?? 0, at);
        camera.LookAlong(0, -35);
        camera.Distance = 22;
        News.Tell($"Welcome, {called}. The water is east.", Tone.Good);
    }

    internal void Steered(u64 tick, u32 number, Vector2 at, Craft craft)
    {
        if (network.GlobalTicks is not { } ticks) return;
        var time = ticks.ExactTickAt(Stopwatch.GetTimestamp());
        var before = _course.Expected(time);
        _course.Steered(tick, number, at, craft);
        _offset += before - _course.Expected(time);
        if (_offset.LengthSquared() > SnapDistance * SnapDistance) _offset = Vector2.Zero;
    }

    internal void Refused(TideAction action, Refusal why)
    {
        if (action == TideAction.EndFight) EndFishing(null, Tone.Bad);
        News.Tell(TideNews.Of(why), Tone.Bad);
    }

    internal void CastOut(bool frenzy)
    {
        Activity = Activity.Waiting;
        if (frenzy) News.Tell("Right into the frenzy", Tone.Good);
    }

    internal void Bite(i32 milliseconds)
    {
        Activity = Activity.Biting;
        BiteEnds = Stopwatch.GetTimestamp() + milliseconds * Stopwatch.Frequency / 1000;
    }

    internal void StartFight(u32 seed, FightRules rules)
    {
        (Activity, Fight, _fightTime, _held, Pulls) = (Activity.Fighting, new Fight(seed, rules), 0, false, false);
        _toggles.Clear();
    }

    internal void EndFishing(string? text, Tone tone)
    {
        (Activity, Fight) = (Activity.Idle, null);
        if (text is not null) News.Tell(text, tone);
    }

    internal void Heard(u32 who, string text)
    {
        _said[who] = (text, Stopwatch.GetTimestamp());
        News.Tell($"{NameOf(who) ?? $"angler{who}"}: {text}", Tone.Quiet);
    }

    internal void Learn(u32[] ids, string[] names)
    {
        for (var i = 0; i < Math.Min(ids.Length, names.Length); i++) _names[ids[i]] = names[i];
    }
}
