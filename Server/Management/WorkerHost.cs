using Common.SpacialPartitioning;
using Server.Common.Networking;
using Server.Common.SpacialPartitioning;
using Server.Core;

namespace Server.Management;

/// <summary>
/// The worker process around its game instance. When the cluster manager assigns an id and region
/// (<see cref="ClusterManagerClient.Init"/>), it creates a service scope for the instance, starts it, and reports the
/// instance's game and management ports. Everything that belongs to one instance (its ports, systems and
/// connections) lives in that scope and goes away with it.
/// </summary>
public sealed class WorkerHost(ILogger<WorkerHost> logger, IServiceProvider provider) : IHostedService, IAsyncDisposable
{
    /// <summary>Serializes instance replacement; <see cref="ClusterManagerClient"/> calls in from its network thread.</summary>
    private readonly SemaphoreSlim _instanceLock = new(1, 1);

    private GameServerInstance? _instance;
    private AsyncServiceScope _instanceScope;

    /// <summary>Set by <see cref="ClusterManagerClient"/> when it starts; the two reference each other.</summary>
    public ClusterManagerClient Client { get; set; } = null!;

    /// <summary>Replaces the running game instance, if any, with a new one for <paramref name="serverId"/>.</summary>
    public void StartInstance(ServerId serverId, SpacialGridInfo gridInfo, RegionAssignment assignment,
        GlobalTickInfo tickInfo)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ReplaceInstanceAsync(serverId, gridInfo, assignment, tickInfo);
            }
            catch (Exception e)
            {
                logger.LogCritical(e, "Could not start game instance {ServerId}", serverId);
            }
        });
    }

    private async Task ReplaceInstanceAsync(ServerId serverId, SpacialGridInfo gridInfo, RegionAssignment assignment,
        GlobalTickInfo tickInfo)
    {
        await _instanceLock.WaitAsync();
        try
        {
            await DisposeInstanceAsync();

            _instanceScope = provider.CreateAsyncScope();
            var services = _instanceScope.ServiceProvider;

            var config = services.GetRequiredService<GameServerInstanceConfig>();
            config.GridInfo = gridInfo;
            config.Id = serverId;
            config.TickInfo = tickInfo;
            config.InitialRegion = assignment;

            _instance = services.GetRequiredService<GameServerInstance>();
            await _instance.InitializeAsync();
            await _instance.StartAsync();

            var gamePort = _instance.ClientEndPoint?.Port
                           ?? throw new InvalidOperationException("The game instance has no game port.");
            var managementPort = _instance.ManagementEndPoint?.Port
                                 ?? throw new InvalidOperationException("The game instance has no management port.");
            Client.ReadyServer(gamePort, managementPort);
        }
        finally
        {
            _instanceLock.Release();
        }
    }

    private async Task DisposeInstanceAsync()
    {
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
