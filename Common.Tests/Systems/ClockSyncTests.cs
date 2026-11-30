using System.Diagnostics;
using Common.Systems;
using Xunit;

namespace Common.Tests.Systems;

public sealed class ClockSyncTests
{
    private const i64 Ms = 1_000_000;

    [Fact]
    public void ASymmetricRoundTripGivesTheExactOffset()
    {
        // Remote is 5 s ahead; 2 ms each way.
        var sample = new ClockSample(SentNs: 100 * Ms, RemoteNs: 5_102 * Ms, ReceivedNs: 104 * Ms);

        Assert.Equal(4 * Ms, sample.RoundTripNs);
        Assert.Equal(5_000 * Ms, sample.OffsetNs);
    }

    [Fact]
    public void TheEstimateAveragesTheFastestRoundTripsAndIgnoresSlowOnes()
    {
        ClockSample[] samples =
        [
            Sample(sent: 0, oneWayOut: 2, oneWayBack: 2, offset: 1_000), // 4 ms, exact
            Sample(sent: 10, oneWayOut: 1, oneWayBack: 3, offset: 1_000), // 4 ms, reads 1 ms low
            Sample(sent: 20, oneWayOut: 3, oneWayBack: 1, offset: 1_000), // 4 ms, reads 1 ms high
            Sample(sent: 30, oneWayOut: 40, oneWayBack: 2, offset: 1_000), // 42 ms, queued on the way out
            Sample(sent: 80, oneWayOut: 2, oneWayBack: 60, offset: 1_000), // 62 ms, queued on the way back
        ];

        Assert.Equal(1_000 * Ms, ClockSample.EstimateOffsetNs(samples, keep: 3));
        Assert.NotEqual(1_000 * Ms, ClockSample.EstimateOffsetNs(samples, keep: 5));
    }

    [Fact]
    public void KeepingMoreSamplesThanThereAreUsesAll()
        => Assert.Equal(7 * Ms, ClockSample.EstimateOffsetNs([Sample(0, 1, 1, offset: 7)], keep: 3));

    [Fact]
    public void ARemoteScheduleMovesByTheOffset()
    {
        var interval = TimeSpan.FromMilliseconds(50);
        var schedule = TickSchedule.FromRemote(remoteTickZeroNs: 10_000 * Ms, (i64)interval.TotalNanoseconds,
            offsetNs: 4_000 * Ms);

        Assert.Equal(LocalClock.ToTimestamp(6_000 * Ms), schedule.TickZeroTimestamp);
        Assert.Equal(interval, schedule.Interval);
    }

    [Fact]
    public void TickAtCountsWholeIntervalsSinceTickZero()
    {
        var schedule = new TickSchedule(LocalClock.ToTimestamp(1_000 * Ms), TimeSpan.FromMilliseconds(50));

        Assert.Equal(0u, schedule.TickAt(LocalClock.ToTimestamp(500 * Ms)));
        Assert.Equal(0u, schedule.TickAt(LocalClock.ToTimestamp(1_049 * Ms)));
        Assert.Equal(1u, schedule.TickAt(LocalClock.ToTimestamp(1_050 * Ms)));
        Assert.Equal(20u, schedule.TickAt(LocalClock.ToTimestamp(2_010 * Ms)));
    }

    [Fact]
    public void NanosecondsAndTimestampsConvertBothWays()
    {
        var now = Stopwatch.GetTimestamp();
        Assert.InRange(LocalClock.ToTimestamp(LocalClock.ToNs(now)) - now, -1, 1);
    }

    [Fact]
    public async Task AStartedTickerSkipsTheTicksBeforeItStarted()
    {
        var interval = TimeSpan.FromMilliseconds(100);
        var tickZero = Stopwatch.GetTimestamp() - LocalClock.ToTimestamp((i64)(interval.TotalNanoseconds * 10.5));
        var first = new TaskCompletionSource<u64>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ticker = new HighResolutionTicker(interval, baseTimestamp: tickZero);
        ticker.OnTick = info => first.TrySetResult(info.Ticks);

        ticker.Start();
        var tick = await first.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Ten whole intervals had passed; a slow test machine may be one tick later, never at tick 0.
        Assert.InRange(tick, 10u, 11u);
    }

    /// <param name="offset">Remote minus local, in ms; all other values in ms too.</param>
    private static ClockSample Sample(i64 sent, i64 oneWayOut, i64 oneWayBack, i64 offset)
    {
        var remoteAnswered = sent + oneWayOut + offset;
        return new ClockSample(sent * Ms, remoteAnswered * Ms, (sent + oneWayOut + oneWayBack) * Ms);
    }
}
