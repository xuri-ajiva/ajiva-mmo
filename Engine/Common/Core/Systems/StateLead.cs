namespace Engine.Common.Core.Systems;

/// <summary>
/// How far a client moves what a server sent forward to its own tick, and how far what it shows stays behind when the
/// network is slower than that.
/// </summary>
/// <param name="max">States older than this many ticks are moved forward only this far.</param>
public sealed class StateLead(u64 max)
{
    private u64 _lastState;

    /// <summary>
    /// How many ticks the client's bodies are behind its own tick: they move on with it from where the last states put
    /// them. Whoever tells a server what the client saw has to subtract it.
    /// </summary>
    public u64 Behind { get; private set; }

    /// <param name="stateTick">The newest tick that a state came from; 0 for none.</param>
    /// <param name="tick">The client's.</param>
    /// <returns>How many ticks to move those states forward.</returns>
    public u64 Take(u64 stateTick, u64 tick)
    {
        var lag = stateTick == 0 || stateTick >= tick ? 0 : tick - stateTick;
        var lead = Math.Min(lag, max);
        if (stateTick == _lastState) return lead;
        _lastState = stateTick;
        Behind = lag - lead;
        return lead;
    }
}
