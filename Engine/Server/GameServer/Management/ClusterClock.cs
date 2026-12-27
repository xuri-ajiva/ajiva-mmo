using Engine.Common.Core.Systems;
using Engine.Interception;
using Engine.Server.Core.Rpc;

namespace Engine.Server.GameServer.Management;

/// <summary>
/// This worker's view of the cluster manager's clock (<see cref="IClusterClock"/>): samples it and turns the
/// manager's tick schedule into one on this machine's clock.
/// </summary>
/// <remarks>Answers arrive on the cluster manager connection's network thread.</remarks>
[ExcludeFromInterception]
public sealed class ClusterClock(ILogger<ClusterClock> logger) : IClusterClockListener
{
    private readonly RemoteClockSampler _sampler = new();

    /// <summary>Samples the manager's clock and returns its tick schedule on this machine's clock.</summary>
    /// <exception cref="TimeoutException">The manager didn't answer a sample in time.</exception>
    /// <exception cref="Engine.Common.Core.Networking.Rpc.RpcException">The connection to the manager is down.</exception>
    public async Task<TickSchedule> SyncAsync(IClusterClock manager, CancellationToken token)
    {
        var result = await _sampler.SyncAsync(manager.RequestSample, token);
        logger.LogDebug("Synced with the cluster manager's clock: offset {Offset}, fastest round trip {RoundTrip}",
            TimeSpan.FromTicks(result.OffsetNs / TimeSpan.NanosecondsPerTick),
            TimeSpan.FromTicks(result.FastestRoundTripNs / TimeSpan.NanosecondsPerTick));
        return result.Schedule;
    }

    public void Sample(i64 workerSentNs, i64 managerNs, i64 tickZeroNs, i64 tickIntervalNs)
        => _sampler.OnSample(workerSentNs, managerNs, tickZeroNs, tickIntervalNs);
}
