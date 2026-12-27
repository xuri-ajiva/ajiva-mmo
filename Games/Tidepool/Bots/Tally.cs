namespace Tidepool.Bots;

/// <summary>What bots noticed since the last <see cref="Take"/>, from all threads.</summary>
public sealed class Tally
{
    private readonly Lock _lock = new();
    private readonly List<f64> _useMs = [], _steerMs = [], _errors = [];
    private i64 _updates, _bytes, _wrong, _missing, _expected, _caught, _refused;

    public void Used(TimeSpan answered) { lock (_lock) _useMs.Add(answered.TotalMilliseconds); }
    public void Steered(TimeSpan answered) { lock (_lock) _steerMs.Add(answered.TotalMilliseconds); }

    /// <summary>The server had a bot somewhere else than the rules say.</summary>
    public void WasWrong(string what)
    {
        Interlocked.Increment(ref _wrong);
        Console.WriteLine($"WRONG: {what}");
    }

    public void Caught() => Interlocked.Increment(ref _caught);
    public void WasRefused() => Interlocked.Increment(ref _refused);

    public void Received(i32 bytes)
    {
        Interlocked.Increment(ref _updates);
        Interlocked.Add(ref _bytes, bytes);
    }

    /// <summary>An observer looked for a bot in its range.</summary>
    /// <param name="error">How far it was from where it is, or null if it wasn't there.</param>
    public void LookedFor(f32? error)
    {
        Interlocked.Increment(ref _expected);
        if (error is { } distance) { lock (_lock) _errors.Add(distance); }
        else Interlocked.Increment(ref _missing);
    }

    public string Take(TimeSpan time, i32 bots)
    {
        lock (_lock)
        {
            var (updates, bytes) = (Interlocked.Exchange(ref _updates, 0), Interlocked.Exchange(ref _bytes, 0));
            var line = $"use {Percentiles(_useMs)} ms | steer {Percentiles(_steerMs)} ms | {updates / time.TotalSeconds / Math.Max(bots, 1):0} updates/s and " +
                       $"{bytes / 1024.0 / time.TotalSeconds / Math.Max(bots, 1):0.0} KiB/s each | missing {Interlocked.Exchange(ref _missing, 0)} of " +
                       $"{Interlocked.Exchange(ref _expected, 0)}, off by {Percentiles(_errors)} | wrong {Interlocked.Exchange(ref _wrong, 0)}, " +
                       $"refused {Interlocked.Exchange(ref _refused, 0)}, caught {Interlocked.Exchange(ref _caught, 0)}";
            _useMs.Clear();
            _steerMs.Clear();
            _errors.Clear();
            return line;
        }
    }

    /// <summary>The median, the 95th and the 99th of a hundred.</summary>
    private static string Percentiles(List<f64> values)
    {
        if (values.Count == 0) return "-";
        values.Sort();
        return string.Join('/', ((f64[])[0.5, 0.95, 0.99]).Select(part => values[(i32)((values.Count - 1) * part)].ToString("0")));
    }
}
