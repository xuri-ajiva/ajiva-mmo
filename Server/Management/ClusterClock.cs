using Common.Systems;
using Interception;
using Server.Common.Rpc;

namespace Server.Management;

/// <summary>
/// This worker's view of the cluster manager's clock (<see cref="IClusterClock"/>): samples it and turns the
/// manager's tick schedule into one on this machine's clock.
/// </summary>
/// <remarks>
/// Samples go one at a time, each after the previous answer, so they don't queue behind each other. Answers arrive on
/// the cluster manager connection's network thread.
/// </remarks>
[ExcludeFromInterception]
public sealed class ClusterClock(ILogger<ClusterClock> logger) : IClusterClockListener
{
    public const i32 SamplesPerSync = 5;

    /// <summary>The offset is the mean of this many fastest round trips.</summary>
    public const i32 SamplesKept = 3;

    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private TaskCompletionSource<Answer>? _pending;
    private i64 _pendingSentNs;

    private readonly record struct Answer(ClockSample Sample, i64 TickZeroNs, i64 TickIntervalNs);

    /// <summary>Samples the manager's clock and returns its tick schedule on this machine's clock.</summary>
    /// <exception cref="TimeoutException">The manager didn't answer a sample in time.</exception>
    /// <exception cref="Common.Networking.Rpc.RpcException">The connection to the manager is down.</exception>
    public async Task<TickSchedule> SyncAsync(IClusterClock manager, CancellationToken token)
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
                    manager.RequestSample(sentNs);
                    last = await pending.Task.WaitAsync(SampleTimeout, token);
                }
                catch (TimeoutException e)
                {
                    throw new TimeoutException(
                        $"The cluster manager didn't answer clock sample {i + 1} within {SampleTimeout}.", e);
                }
                finally
                {
                    Volatile.Write(ref _pending, null);
                }

                samples[i] = last.Sample;
            }

            var offsetNs = ClockSample.EstimateOffsetNs(samples, SamplesKept);
            logger.LogDebug("Synced with the cluster manager's clock: offset {Offset}, fastest round trip {RoundTrip}",
                TimeSpan.FromTicks(offsetNs / TimeSpan.NanosecondsPerTick),
                TimeSpan.FromTicks(samples.Min(s => s.RoundTripNs) / TimeSpan.NanosecondsPerTick));
            return TickSchedule.FromRemote(last.TickZeroNs, last.TickIntervalNs, offsetNs);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public void Sample(i64 workerSentNs, i64 managerNs, i64 tickZeroNs, i64 tickIntervalNs)
    {
        var receivedNs = LocalClock.NowNs();
        // A late answer to a sample that already timed out doesn't match the one being waited for.
        if (workerSentNs != Volatile.Read(ref _pendingSentNs)) return;
        Volatile.Read(ref _pending)?.TrySetResult(
            new Answer(new ClockSample(workerSentNs, managerNs, receivedNs), tickZeroNs, tickIntervalNs));
    }
}
