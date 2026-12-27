using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Rpc;
using Engine.Server.Core.SpacialPartitioning;
using Engine.Server.GameServer;

namespace Engine.Server.GameServer.Management;

/// <summary>
/// The worker process around its game instance. When the cluster manager assigns an id and region
/// (<see cref="ClusterManagerClient.Init"/>), it syncs its ticks with the manager's clock, creates a service scope for
/// the instance, starts it, and reports the instance's game and management ports. Until then the worker is registered
/// but not ready. Everything that belongs to one instance (its ports, systems and connections) lives in that scope and
/// goes away with it.
/// </summary>
public sealed class WorkerHost(ILogger<WorkerHost> logger, IServiceProvider provider, ClusterClock clock)
    : IHostedService, IAsyncDisposable
{
    /// <summary>How often a running instance resyncs its ticks, against clock drift.</summary>
    private static readonly TimeSpan ResyncInterval = TimeSpan.FromSeconds(60);

    /// <summary>Corrections smaller than this are measurement noise and are left alone.</summary>
    private static readonly TimeSpan RetimeThreshold = TimeSpan.FromMilliseconds(1);

    /// <summary>Serializes instance replacement; <see cref="ClusterManagerClient"/> calls in from its network thread.</summary>
    private readonly SemaphoreSlim _instanceLock = new(1, 1);

    private GameServerInstance? _instance;

    /// <summary>
    /// Guards <see cref="_level"/> and <see cref="_running"/>: a level asked for while an instance starts is either in
    /// its configuration or loaded once it runs.
    /// </summary>
    private readonly Lock _levelLock = new();
    private string? _level;
    private GameServerInstance? _running;

    private AsyncServiceScope _instanceScope;
    private CancellationTokenSource? _resync;
    private Task _resyncLoop = Task.CompletedTask;

    /// <summary>Set by <see cref="ClusterManagerClient"/> when it starts; the two reference each other.</summary>
    public ClusterManagerClient Client { get; set; } = null!;

    /// <summary>Replaces the running game instance, if any, with a new one for <paramref name="serverId"/>.</summary>
    public void StartInstance(ServerId serverId, SpacialGridInfo gridInfo, RegionAssignment assignment,
        string playerTransport, string? level = null, u64 worldSeed = 0)
    {
        lock (_levelLock) _level = level;
        _ = Task.Run(async () =>
        {
            try
            {
                await ReplaceInstanceAsync(serverId, gridInfo, assignment, playerTransport, worldSeed);
            }
            catch (Exception e)
            {
                logger.LogCritical(e, "Could not start game instance {ServerId}", serverId);
            }
        });
    }

    /// <summary>Switches the game instance's level, also of one that is still starting.</summary>
    public void LoadLevel(string level, bool clearEntities)
    {
        lock (_levelLock)
        {
            _level = level;
            _running?.LoadLevel(level, clearEntities);
        }
    }

    private async Task ReplaceInstanceAsync(ServerId serverId, SpacialGridInfo gridInfo, RegionAssignment assignment,
        string playerTransport, u64 worldSeed)
    {
        await _instanceLock.WaitAsync();
        try
        {
            await DisposeInstanceAsync();

            logger.LogInformation("Syncing ticks with the cluster manager's clock");
            var schedule = await clock.SyncAsync(Client.Clock, CancellationToken.None);
            logger.LogInformation("Ticks synced: tick 0 at Stopwatch timestamp {TickZero}, every {Interval}",
                schedule.TickZeroTimestamp, schedule.Interval);

            _instanceScope = provider.CreateAsyncScope();
            var services = _instanceScope.ServiceProvider;

            var config = services.GetRequiredService<GameServerInstanceConfig>();
            config.GridInfo = gridInfo;
            config.Id = serverId;
            config.TickSchedule = schedule;
            config.InitialRegion = assignment;
            config.WorldSeed = worldSeed;
            config.PlayerTransport = playerTransport;
            string? level;
            lock (_levelLock) config.Level = level = _level;

            _instance = services.GetRequiredService<GameServerInstance>();
            await _instance.InitializeAsync();
            await _instance.StartAsync();
            lock (_levelLock)
            {
                _running = _instance;
                if (_level is { } latest && latest != level) _running.LoadLevel(latest, clearEntities: false);
            }

            var gamePort = _instance.ClientEndPoint?.Port
                           ?? throw new InvalidOperationException("The game instance has no game port.");
            var managementPort = _instance.ManagementEndPoint?.Port
                                 ?? throw new InvalidOperationException("The game instance has no management port.");
            Client.ReadyServer(gamePort, managementPort);

            _resync = new CancellationTokenSource();
            _resyncLoop = ResyncAsync(_instance, _resync.Token);
        }
        finally
        {
            _instanceLock.Release();
        }
    }

    private async Task ResyncAsync(GameServerInstance instance, CancellationToken token)
    {
        while (true)
        {
            try
            {
                await Task.Delay(ResyncInterval, token);
                var schedule = await clock.SyncAsync(Client.Clock, token);
                var correction = instance.Retime(schedule, RetimeThreshold);
                if (correction != TimeSpan.Zero)
                    logger.LogInformation("Moved tick 0 by {Correction} after a clock resync", correction);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is TimeoutException or RpcException)
            {
                logger.LogWarning(e, "Clock resync with the cluster manager failed; keeping the current tick schedule");
            }
        }
    }

    private async Task DisposeInstanceAsync()
    {
        if (_resync is not null)
        {
            await _resync.CancelAsync();
            await _resyncLoop;
            _resync.Dispose();
            _resync = null;
        }

        lock (_levelLock) _running = null;
        if (_instance is null) return;
        await _instance.DisposeAsync();
        await _instanceScope.DisposeAsync();
        _instance = null;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _instanceLock.WaitAsync(cancellationToken);
        try
        {
            await DisposeInstanceAsync();
        }
        finally
        {
            _instanceLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        _instanceLock.Dispose();
    }
}
