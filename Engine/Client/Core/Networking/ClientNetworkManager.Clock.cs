using System.Diagnostics;
using System.Runtime.CompilerServices;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.Systems;

namespace Engine.Client.Core.Networking;

/// <summary>The cluster's global tick, from the gateway's clock (<see cref="IGatewayClock"/>).</summary>
public partial class ClientNetworkManager : IGatewayClockClient
{
    private static readonly TimeSpan ClockResyncInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClockRetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ClockCheckInterval = TimeSpan.FromSeconds(1);

    private readonly RemoteClockSampler _gatewayClock = new();
    private volatile StrongBox<TickSchedule>? _globalTicks;
    private Task? _clockSyncTask;

    /// <summary>
    /// When the cluster's ticks happen on this machine's clock, the schedule every worker follows; <c>null</c> until
    /// synced with the gateway, and again while it is disconnected. Resynced every minute against drift.
    /// </summary>
    public TickSchedule? GlobalTicks => _globalTicks?.Value;

    /// <summary>The cluster's tick now, or <c>null</c> before the clock is synced.</summary>
    public u64? GlobalTick => GlobalTicks?.TickAt(Stopwatch.GetTimestamp());

    void IGatewayClockClient.Sample(i64 clientSentNs, i64 managerNs, i64 tickZeroNs, i64 tickIntervalNs)
        => _gatewayClock.OnSample(clientSentNs, managerNs, tickZeroNs, tickIntervalNs);

    private async Task RunClockSync(CancellationToken token)
    {
        var nextSync = 0L;
        while (!token.IsCancellationRequested)
        {
            if (!Gateway.Client.IsConnected)
            {
                // Another cluster manager may answer after a reconnect.
                _globalTicks = null;
                nextSync = 0;
            }
            else if (Stopwatch.GetTimestamp() >= nextSync)
            {
                try
                {
                    var clock = Gateway.Client.GetProxy<IGatewayClock>();
                    var result = await _gatewayClock.SyncAsync(clock.RequestSample, token);
                    _globalTicks = new StrongBox<TickSchedule>(result.Schedule);
                    nextSync = Stopwatch.GetTimestamp() + (i64)(ClockResyncInterval.TotalSeconds * Stopwatch.Frequency);
                    logger.LogDebug("Synced with the gateway's clock: offset {Offset}, fastest round trip {RoundTrip}",
                        TimeSpan.FromTicks(result.OffsetNs / TimeSpan.NanosecondsPerTick),
                        TimeSpan.FromTicks(result.FastestRoundTripNs / TimeSpan.NanosecondsPerTick));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e) when (e is TimeoutException or RpcException)
                {
                    logger.LogDebug(e, "Clock sync with the gateway failed; retrying in {Delay}", ClockRetryInterval);
                    nextSync = Stopwatch.GetTimestamp() + (i64)(ClockRetryInterval.TotalSeconds * Stopwatch.Frequency);
                }
            }

            await Task.Delay(ClockCheckInterval, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
