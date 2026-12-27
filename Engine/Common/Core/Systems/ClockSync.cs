using System.Diagnostics;
using Engine.Interception;

namespace Engine.Common.Core.Systems;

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

    /// <summary>Like <see cref="TickAt"/>, with the part of the next tick that has passed.</summary>
    public f64 ExactTickAt(i64 timestamp) => timestamp <= TickZeroTimestamp
        ? 0
        : (timestamp - TickZeroTimestamp) / (Interval.TotalSeconds * Stopwatch.Frequency);
}

/// <summary>
/// Samples a remote clock, one round trip at a time so samples don't queue behind each other, and moves the remote's
/// tick schedule onto this machine's clock. The caller sends each request; whoever receives the answer passes it to
/// <see cref="OnSample"/>, on any thread. Workers use it with the cluster manager, clients with its gateway.
/// </summary>
[ExcludeFromInterception]
public sealed class RemoteClockSampler
{
    public const i32 SamplesPerSync = 5;

    /// <summary>The offset is the mean of this many fastest round trips.</summary>
    public const i32 SamplesKept = 3;

    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private TaskCompletionSource<Answer>? _pending;
    private i64 _pendingSentNs;

    private readonly record struct Answer(ClockSample Sample, i64 TickZeroNs, i64 TickIntervalNs);

    /// <summary>What one sync found.</summary>
    /// <param name="OffsetNs">Remote clock minus local clock.</param>
    public readonly record struct Result(TickSchedule Schedule, i64 OffsetNs, i64 FastestRoundTripNs);

    /// <summary>Samples the remote clock and returns its tick schedule on this machine's clock.</summary>
    /// <param name="request">Sends a sample request carrying this clock's nanoseconds, which the answer echoes.</param>
    /// <exception cref="TimeoutException">The remote didn't answer a sample in time.</exception>
    public async Task<Result> SyncAsync(Action<i64> request, CancellationToken token)
    {
        await _syncLock.WaitAsync(token);
        try
        {
            var samples = new ClockSample[SamplesPerSync];
            Answer last = default;
            for (var i = 0; i < SamplesPerSync; i++)
            {
                var pending = new TaskCompletionSource<Answer>(TaskCreationOptions.RunContinuationsAsynchronously);
                var sentNs = LocalClock.NowNs();
                Volatile.Write(ref _pendingSentNs, sentNs);
                Volatile.Write(ref _pending, pending);
                try
                {
                    request(sentNs);
                    last = await pending.Task.WaitAsync(SampleTimeout, token);
                }
                catch (TimeoutException e)
                {
                    throw new TimeoutException($"The remote clock didn't answer sample {i + 1} within {SampleTimeout}.", e);
                }
                finally
                {
                    Volatile.Write(ref _pending, null);
                }

                samples[i] = last.Sample;
            }

            var offsetNs = ClockSample.EstimateOffsetNs(samples, SamplesKept);
            return new Result(TickSchedule.FromRemote(last.TickZeroNs, last.TickIntervalNs, offsetNs), offsetNs,
                samples.Min(s => s.RoundTripNs));
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>An answer to a request <see cref="SyncAsync"/> sent.</summary>
    /// <param name="remoteNs">The remote clock when it answered.</param>
    /// <param name="tickZeroNs">When the remote's tick 0 is scheduled, on its clock.</param>
    public void OnSample(i64 sentNs, i64 remoteNs, i64 tickZeroNs, i64 tickIntervalNs)
    {
        var receivedNs = LocalClock.NowNs();
        // A late answer to a sample that already timed out doesn't match the one being waited for.
        if (sentNs != Volatile.Read(ref _pendingSentNs)) return;
        Volatile.Read(ref _pending)?.TrySetResult(
            new Answer(new ClockSample(sentNs, remoteNs, receivedNs), tickZeroNs, tickIntervalNs));
    }
}
