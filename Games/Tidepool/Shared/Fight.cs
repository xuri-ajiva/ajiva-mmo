namespace Tidepool;

public enum FightStyle : u8
{
    Steady,
    Darter,
    Bulldog,
    Runner,
    Jumper,
}

/// <summary>What makes a fight hard or easy. All of a client's and the server's fight comes from this and the seed.</summary>
/// <param name="BarHeight">Of the bar the player keeps on the fish, of 1.</param>
/// <param name="Fill">Progress in a tick with the fish in the bar.</param>
/// <param name="Drain">And what is lost without.</param>
/// <param name="Speed">Of the fish.</param>
/// <param name="Rest">How long it stays with a direction.</param>
public readonly record struct FightRules(f64 BarHeight, f64 Fill, f64 Drain, f64 Speed, f64 Rest, FightStyle Style);

/// <summary>
/// The fight with a hooked fish: the player holds and releases a button to keep a bar on the fish. The client plays it at 60
/// ticks a second and tells the server only when the button changed; the server plays it again and comes to the same end.
/// </summary>
/// <remarks>Only adds, multiplies, divides and rounds down, which every machine does the same.</remarks>
public sealed class Fight(u32 seed, FightRules rules)
{
    public const i32 TickRate = 60, MaxTicks = 7200;

    /// <summary>The fish gets no head start: nothing drains before this tick.</summary>
    private const i32 Grace = 60;

    private f64 _random = seed;
    private f64 _barSpeed, _target = 0.5, _speed, _wait;

    /// <summary>The bar's lower end.</summary>
    public f64 Bar { get; private set; } = 0.5 - rules.BarHeight / 2;

    public f64 Fish { get; private set; } = 0.5;

    /// <summary>The fish is landed at 1 and gone at 0.</summary>
    public f64 Progress { get; private set; } = 0.3;

    public bool IsInside { get; private set; }
    public i32 Tick { get; private set; }
    public f64 BarHeight => rules.BarHeight;

    /// <returns>Whether the fish was landed, or null while the fight goes on.</returns>
    public bool? Step(bool held)
    {
        _barSpeed = (held ? _barSpeed + 0.0011 : _barSpeed - 0.0011) * 0.93;
        Bar += _barSpeed;
        var top = 1 - rules.BarHeight;
        if (Bar < 0) (Bar, _barSpeed) = (0, 0);
        if (Bar > top) (Bar, _barSpeed) = (top, 0);

        if (--_wait <= 0) Turn();
        Fish += (_target - Fish) * _speed;
        IsInside = Fish >= Bar && Fish <= Bar + rules.BarHeight;
        if (IsInside) Progress += rules.Fill;
        else if (Tick >= Grace) Progress -= rules.Drain;
        Tick++;
        if (Progress >= 1) return true;
        return Progress <= 0 || Tick >= MaxTicks ? false : null;
    }

    /// <summary>The fish goes for another place.</summary>
    private void Turn()
    {
        var (a, b) = (Draw(), Draw());
        switch (rules.Style)
        {
            case FightStyle.Steady:
                Go(0.2 + a * 0.6, 90 + b * 60, 0.015);
                break;
            case FightStyle.Darter:
                Go(Math.Clamp(Fish + (a - 0.5) * 0.5, 0.05, 0.95), 14 + b * 22, 0.09);
                break;
            case FightStyle.Bulldog:
                Go(a * a * 0.7, 40 + b * 50, 0.035);
                break;
            case FightStyle.Runner:
                Go(Fish < 0.5 ? 0.75 + a * 0.2 : 0.05 + a * 0.2, 80 + b * 90, 0.012);
                break;
            default:
                var c = Draw();
                if (a < 0.3) Go(0.85 + b * 0.13, 25 + c * 20, 0.12);
                else Go(0.15 + b * 0.35, 50 + c * 60, 0.02);
                break;
        }

        void Go(f64 target, f64 wait, f64 speed) =>
            (_target, _wait, _speed) = (target, Math.Floor(wait * rules.Rest), speed * rules.Speed);
    }

    private f64 Draw()
    {
        _random = (_random * 1664525 + 1013904223) % 4294967296;
        return _random / 4294967296;
    }

    /// <summary>Plays a whole fight.</summary>
    /// <param name="toggles">The ticks in which the button changed, each later than the one before.</param>
    public static (bool Landed, i32 Ticks) Replay(u32 seed, FightRules rules, ReadOnlySpan<u16> toggles)
    {
        var fight = new Fight(seed, rules);
        var (held, next) = (false, 0);
        while (true)
        {
            for (; next < toggles.Length && toggles[next] <= fight.Tick; next++) held = !held;
            if (fight.Step(held) is { } landed) return (landed, fight.Tick);
        }
    }
}
