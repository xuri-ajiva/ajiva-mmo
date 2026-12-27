using System.Diagnostics;
using System.Net;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;
using Engine.Server.GameServer.Border;
using Engine.Server.GameServer.Games;
using Engine.Server.GameServer.Management;
using Engine.Server.GameServer.Systems;
using Engine.Server.Core.Rpc;
using Engine.Server.Core.SpacialPartitioning;
using Engine.Server.Core;

namespace Engine.Server.GameServer;

/// <summary>
/// Configuration for a game server instance
/// </summary>
public class GameServerInstanceConfig
{
    public ServerId Id { get; set; } = ServerId.Invalid;
    public SpacialGridInfo GridInfo { get; set; } = new();
    public RegionAssignment InitialRegion { get; set; } = new();
    /// <summary>The level assigned by the cluster manager, if any; overrides <see cref="ServerConfiguration.Level"/>.</summary>
    public string? Level { get; set; }
    /// <summary>The cluster manager's; see <see cref="Engine.Common.Core.Assets.WorldRoot"/>.</summary>
    public u64 WorldSeed { get; set; }
    /// <summary>The scheme that players connect with.</summary>
    public string PlayerTransport { get; set; } = LinkTransports.DefaultScheme;
    /// <summary>When this instance's ticks happen; synced with the cluster manager before the instance starts.</summary>
    public TickSchedule TickSchedule { get; set; } = new(0, TimeSpan.FromMilliseconds(50));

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
    /// <summary>The tick <see cref="TraceTick"/> asked for and the trace it continues. Tick thread only.</summary>
    private (u64 Tick, ActivityContext Parent)? _tracedTick;

    // Systems
    private NetworkSystem _networkSystem = null!;
    private NServerEcs _world = null!;
    private ManagementSystem _managementSystem = null!;
    private PhysicsSystem _physicsSystem = null!;
    internal TransactionSystem TransactionSystem = null!;

    private bool _isInitialized;
    private bool _isRunning;

    private readonly HighResolutionTicker _highResolutionTicker =
        new(config.TickSchedule.Interval, baseTimestamp: config.TickSchedule.TickZeroTimestamp,
            instrumentation: instrumentation)
        {
            MaxCatchUpTicks = i32.Max(2, (i32)(MaxCatchUp / config.TickSchedule.Interval)),
        };

    /// <summary>
    /// How many late ticks run back to back, in time that should have passed. Players hear nothing of the world
    /// meanwhile, so this is also about the longest that takes on a server that is too slow.
    /// </summary>
    private static readonly TimeSpan MaxCatchUp = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan OverloadLogInterval = TimeSpan.FromSeconds(10);
    private TimeSpan _slip, _slippedSinceLog;
    private i64 _overloadLogged;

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
        _world.Reset(config.GridInfo, config.InitialRegion.Area);

        systemManager.RegisterSystem(_networkSystem = serviceProvider.GetRequiredService<NetworkSystem>());
        systemManager.RegisterSystem(_managementSystem = serviceProvider.GetRequiredService<ManagementSystem>());
        // After the management port, which receives what neighbours send, and before the chunks go out, so players hear
        // about a handover before the chunk that has the entity under its new name.
        systemManager.RegisterSystem(serviceProvider.GetRequiredService<BorderSystem>());
        systemManager.RegisterSystem(serviceProvider.GetRequiredService<ChunkSystem>());
        systemManager.RegisterSystem(serviceProvider.GetRequiredService<GameLogicSystem>());
        foreach (var system in serviceProvider.GetServices<IGameSystem>()) systemManager.RegisterSystem(system);
        systemManager.RegisterSystem(serviceProvider.GetRequiredService<FreeMotionSystem>());
        systemManager.RegisterSystem(_physicsSystem = serviceProvider.GetRequiredService<PhysicsSystem>());
        systemManager.RegisterSystem(serviceProvider.GetRequiredService<StructureSystem>());
        systemManager.RegisterSystem(TransactionSystem = serviceProvider.GetRequiredService<TransactionSystem>());

        await systemManager.InitializeAsync();
        _highResolutionTicker.OnTick = RunTick;

        _isInitialized = true;
        logger.LogInformation("Game server instance {ServerId} initialized", config.Id);
    }

    /// <summary>
    /// How many connections a traced tick passes its trace to. Without a limit every player's client would join the
    /// trace with the chunks it was sent.
    /// </summary>
    private const i32 TracedTickConnections = 16;

    private void RunTick(UpdateInfo info)
    {
        if (_tracedTick is { } traced && info.Ticks >= traced.Tick)
        {
            _tracedTick = null;
            using var trace = instrumentation.BeginTrace($"{config.Id} tick {info.Ticks}", traced.Parent);
            if (traced.Tick != 0 && info.Ticks != traced.Tick)
                trace.Activity?.SetTag("ajiva.tick.requested", traced.Tick); // the call came too late for it
            RpcTraceContext.LimitConnections(trace.Activity, TracedTickConnections);
            TickSystems(info);
        }
        else
        {
            TickSystems(info);
        }

        metrics.SetWorldSize(_networkSystem.PlayerCount, _world.EntityCount);
        ReportOverload();
    }

    /// <summary>The ticks have given up on time they were behind: this worker has more to do than it can.</summary>
    private void ReportOverload()
    {
        var slip = _highResolutionTicker.Slip;
        metrics.SetTickSlip(slip, slip - _slip);
        if (slip > _slip) _slippedSinceLog += slip - _slip;
        _slip = slip;
        if (_slippedSinceLog == TimeSpan.Zero) return;
        if (_overloadLogged != 0 && Stopwatch.GetElapsedTime(_overloadLogged) < OverloadLogInterval) return;
        logger.LogWarning(
            "Overloaded: ticks can't keep up and lost {Lost} since the last report; they are {Behind} behind the cluster now",
            _slippedSinceLog, slip);
        _slippedSinceLog = TimeSpan.Zero;
        _overloadLogged = Stopwatch.GetTimestamp();
    }

    private void TickSystems(UpdateInfo info)
    {
        _networkSystem.BeginSendBatch();
        try
        {
            systemManager.Tick(info);
        }
        finally
        {
            if (!info.CatchingUp) _networkSystem.EndSendBatch(); // else the next tick ends it, right after this one
        }
    }

    /// <summary>
    /// Moves tick 0 to <paramref name="schedule"/>'s, unless it moved less than <paramref name="threshold"/>. Returns
    /// the correction made (positive: ticks now happen later), or zero. Thread safe.
    /// </summary>
    public TimeSpan Retime(TickSchedule schedule, TimeSpan threshold)
    {
        var correction = Stopwatch.GetElapsedTime(_highResolutionTicker.TickZeroTimestamp, schedule.TickZeroTimestamp);
        if (correction.Duration() < threshold) return TimeSpan.Zero;
        _highResolutionTicker.Retime(schedule.TickZeroTimestamp);
        return correction;
    }

    public void TraceTick(u64 tick)
    {
        if (Activity.Current is { } call)
            _tracedTick = (tick, call.Context);
        else
            logger.LogWarning("TraceTick was called without a trace; nothing to continue");
    }

    /// <summary>Switches the instance's static level collision, optionally clearing existing entities. Call once it is started.</summary>
    public void LoadLevel(string level, bool clearEntities) => _physicsSystem.LoadLevel(level, clearEntities);

    /// <summary>
    /// Start the server instance
    /// </summary>
    public async Task StartAsync()
    {
        if (!_isInitialized)
            await InitializeAsync();

        if (_isRunning) return;

        logger.LogInformation("Starting game server instance {ServerId}", config.Id);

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