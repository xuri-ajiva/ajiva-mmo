using System.Diagnostics;

namespace Common.Systems;

/// <summary>
/// Nanoseconds on this process's <see cref="Stopwatch"/> clock. A Stopwatch timestamp means nothing on another
/// machine, so clocks are compared through <see cref="ClockSample"/> offsets, never by sending raw timestamps.
/// </summary>
public static class LocalClock
{
    public static i64 NowNs() => ToNs(Stopwatch.GetTimestamp());

    public static i64 ToNs(i64 timestamp) => (i64)((Int128)timestamp * 1_000_000_000 / Stopwatch.Frequency);

    public static i64 ToTimestamp(i64 ns) => (i64)((Int128)ns * Stopwatch.Frequency / 1_000_000_000);
}

/// <summary>
/// One round trip to a remote clock. <see cref="SentNs"/> and <see cref="ReceivedNs"/> are local nanoseconds,
/// <see cref="RemoteNs"/> is what the remote clock read when it answered.
/// </summary>
public readonly record struct ClockSample(i64 SentNs, i64 RemoteNs, i64 ReceivedNs)
{
    public i64 RoundTripNs => ReceivedNs - SentNs;

    /// <summary>Remote clock minus local clock, assuming the remote answered halfway through the round trip.</summary>
    public i64 OffsetNs => RemoteNs - (SentNs + RoundTripNs / 2);

    /// <summary>
    /// The mean offset of the <paramref name="keep"/> samples with the shortest round trips. A slow round trip is
    /// usually a lopsided one (queued in one direction), so it says the least about the offset.
    /// </summary>
    public static i64 EstimateOffsetNs(ReadOnlySpan<ClockSample> samples, i32 keep)
    {
        if (samples.IsEmpty) throw new ArgumentException("No clock samples.", nameof(samples));
        if (keep <= 0) throw new ArgumentOutOfRangeException(nameof(keep), keep, "Keep at least one sample.");

        var sorted = samples.ToArray();
        Array.Sort(sorted, static (a, b) => a.RoundTripNs.CompareTo(b.RoundTripNs));
        var used = Math.Min(keep, sorted.Length);
        Int128 sum = 0;
        for (var i = 0; i < used; i++)
            sum += sorted[i].OffsetNs;
        return (i64)(sum / used);
    }
}

/// <summary>
/// When ticks happen on this machine: tick <c>n</c> is scheduled at <see cref="TickZeroTimestamp"/> plus
/// <c>n</c> intervals, in <see cref="Stopwatch"/> timestamps.
/// </summary>
public readonly record struct TickSchedule(i64 TickZeroTimestamp, TimeSpan Interval)
{
    /// <summary>
    /// The schedule of a remote clock, moved onto this machine's clock.
    /// </summary>
    /// <param name="remoteTickZeroNs">The remote's tick 0, in its own nanoseconds.</param>
    /// <param name="offsetNs">Remote clock minus local clock (<see cref="ClockSample.EstimateOffsetNs"/>).</param>
    public static TickSchedule FromRemote(i64 remoteTickZeroNs, i64 intervalNs, i64 offsetNs)
        => new(LocalClock.ToTimestamp(remoteTickZeroNs - offsetNs), TimeSpan.FromTicks(intervalNs / TimeSpan.NanosecondsPerTick));

    /// <summary>The last tick scheduled at or before <paramref name="timestamp"/>; 0 before tick 0.</summary>
    public u64 TickAt(i64 timestamp)
    {
        var intervalTicks = LocalClock.ToTimestamp((i64)Interval.TotalNanoseconds);
        if (intervalTicks <= 0) throw new InvalidOperationException($"Tick interval {Interval} is not positive.");
        return timestamp <= TickZeroTimestamp ? 0 : (u64)((timestamp - TickZeroTimestamp) / intervalTicks);
    }
}
