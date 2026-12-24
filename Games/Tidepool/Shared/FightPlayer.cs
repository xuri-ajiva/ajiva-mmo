namespace Tidepool;

/// <summary>Plays a <see cref="Fight"/> the way a person might, for bots and tests.</summary>
public sealed class FightPlayer
{
    /// <summary>As in ten decisions a second.</summary>
    private const i32 Reaction = 6;

    /// <summary>How far ahead it reckons where the bar will be, in ticks.</summary>
    private const i32 Ahead = 12;

    private readonly List<u16> _toggles = [];
    private f64 _bar = f64.NaN;
    private bool _held;

    /// <summary>The ticks in which it changed the button, for <see cref="ITidePlayer.EndFight"/>.</summary>
    public IReadOnlyList<u16> Toggles => _toggles;

    /// <returns>Whether to hold the button in the fight's next tick.</returns>
    public bool Hold(Fight fight)
    {
        var speed = f64.IsNaN(_bar) ? 0 : fight.Bar - _bar;
        _bar = fight.Bar;
        if (fight.Tick % Reaction != 0) return _held;
        var hold = fight.Fish > fight.Bar + fight.BarHeight / 2 + speed * Ahead;
        if (hold != _held) _toggles.Add((u16)fight.Tick);
        return _held = hold;
    }
}
