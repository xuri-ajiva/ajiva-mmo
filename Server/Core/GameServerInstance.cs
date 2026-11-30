using System.Diagnostics;
using System.Net;
using Common;
using Common.SpacialPartitioning;
using Common.Systems;
using Server.Management;
using Server.Systems;
using Server.Common.Rpc;
using Server.Common.SpacialPartitioning;
using Server.Common.Core;

namespace Server.Core;

/// <summary>
/// Configuration for a game server instance
/// </summary>
public class GameServerInstanceConfig
{
    public ServerId Id { get; set; } = ServerId.Invalid;
    public SpacialGridInfo GridInfo { get; set; } = new();
    public RegionAssignment InitialRegion { get; set; } = new();
    public GlobalTickInfo TickInfo { get; set; } = new(TimeSpan.FromMilliseconds(50), 0, 0, 0);

    public void Validate()
    {
        if (Id == ServerId.Invalid)
            throw new InvalidOperationException("ServerId is invalid.");
        if (GridInfo.ChunkSize is { X: <= 0 } or { Y: <= 0 } or { Z: <= 0 })
            throw new InvalidOperationException("ChunkSize must be greater than zero.");
    }
}

/// <summary>
/// A complete game server instance that manages all server systems
/// </summary>
/// <remarks>
/// <see cref="IWorkerDiagnostics"/> calls arrive from the management port's poll inside a tick, on the tick thread.
/// </remarks>
public class GameServerInstance(
    ILogger<GameServerInstance> logger,
    IServiceProvider serviceProvider,
    ISystemManager systemManager,
    GameServerInstanceConfig config,
    Instrumentation instrumentation,
    ServerMetrics metrics) : IWorkerDiagnostics, IAsyncDisposable
{
    private ActivityContext? _traceNextTick;

    // Systems
    private NetworkSystem _networkSystem = null!;
    private NServerEcs _world = null!;
    private ManagementSystem _managementSystem = null!;
    internal TransactionSystem TransactionSystem = null!;

    private bool _isInitialized;
    private bool _isRunning;

    private readonly HighResolutionTicker _highResolutionTicker =
        new(config.TickInfo.TickInterval, config.TickInfo.TickServer, config.TickInfo.TimestampServer,
            instrumentation: instrumentation);

    public RegionAssignment AssignedRegion => config.InitialRegion;
    public IPEndPoint? ClientEndPoint => _networkSystem?.LocalEndPoint;
    public IPEndPoint? ManagementEndPoint => _managementSystem?.LocalEndPoint;

    /// <summary>
    /// Initialize the server instance with all systems
    /// </summary>
    public async Task InitializeAsync()
    {
        if (_isInitialized) return;

        logger.LogInformation("Initializing game server instance {ServerId} for region {Region}",
            config.Id, config.InitialRegion);

        config.Validate();

        _world = serviceProvider.GetRequiredService<NServerEcs>();
        _world.Grid = new SpacialGrid(config.GridInfo);

        systemManager.RegisterSystem(_networkSystem = serviceProvider.GetRequiredService<NetworkSystem>());
        systemManager.RegisterSystem(_managementSystem = serviceProvider.GetRequiredService<ManagementSystem>());
        systemManager.RegisterSystem(serviceProvider.GetRequiredService<ChunkSystem>());
        systemManager.RegisterSystem(serviceProvider.GetRequiredService<GameLogicSystem>());
        systemManager.RegisterSystem(serviceProvider.GetRequiredService<SimplePhysicsSystem>());
        systemManager.RegisterSystem(TransactionSystem = serviceProvider.GetRequiredService<TransactionSystem>());

        await systemManager.InitializeAsync();
        _highResolutionTicker.OnTick = RunTick;

        _isInitialized = true;
        logger.LogInformation("Game server instance {ServerId} initialized", config.Id);
    }

    private void RunTick(UpdateInfo info)
    {
        if (_traceNextTick is { } parent)
        {
            _traceNextTick = null;
            using var trace = instrumentation.BeginTrace($"{config.Id} tick {info.Ticks}", parent);
            systemManager.Tick(info);
        }
        else
        {
            systemManager.Tick(info);
        }

        metrics.SetWorldSize(_networkSystem.PlayerCount, _world.EntityCount);
    }

    public void TraceNextTick()
    {
        if (Activity.Current is { } call)
            _traceNextTick = call.Context;
        else
            logger.LogWarning("TraceNextTick was called without a trace; nothing to continue");
    }

    /// <summary>
    /// Start the server instance
    /// </summary>
    public async Task StartAsync()
    {
        if (!_isInitialized)
            await InitializeAsync();

        if (_isRunning) return;

        logger.LogInformation("Starting game server instance {ServerId}", config.Id);

        // Create and demo entities
        // DemoLevel.LoadLevel(serviceProvider.GetRequiredService<NServerEcs>(), AssignedRegion, config.Id);

        await systemManager.StartAsync();
        _highResolutionTicker.Start();

        _isRunning = true;
        logger.LogInformation("Game server instance {ServerId} started. Client endpoint: {ClientEndPoint}",
            config.Id, ClientEndPoint);
    }

    /// <summary>
    /// Stop the server instance
    /// </summary>
    public async Task StopAsync()
    {
        if (!_isRunning) return;
        _highResolutionTicker.Stop();
        await systemManager.StopAsync();
        metrics.SetWorldSize(0, 0);
        _isRunning = false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_isRunning)
        {
            await StopAsync();
        }

        await systemManager.DisposeAsync();
        logger.LogInformation("Game server instance {ServerId} disposed", config.Id);
    }
}