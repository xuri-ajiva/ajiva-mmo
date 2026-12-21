using System.Diagnostics;
using System.Numerics;
using Client.Networking;
using Client.Renderer;
using Client.Renderer.PbrRenderer;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using Common.Systems;
using Interception;

namespace Client.Game;

/// <summary>
/// Moves the bodies this client sees between the servers' updates (P5): the same <see cref="EcsPhysics"/> the workers
/// run, stepped on the cluster's tick schedule. Servers send a body when the client can't work it out (it wakes, falls
/// asleep, hits something, changes chunk) and as a correction every few seconds; the renderer glides to those.
/// </summary>
/// <remarks>
/// The static world is the collision of the level the <see cref="Scene"/> shows, loaded in the background; until then,
/// or without an asset server, a flat ground at y = 0 stands in, like on the workers. Bodies the server put to sleep
/// stay where the server has them (<see cref="EcsPhysics.HoldBodiesAtRest"/>). Bodies farther than
/// <see cref="SimulationChunks"/> chunks from the camera only move on along their last velocity (P6): the client has
/// chunks up to 16 away, so what it simulates never touches what it doesn't have.
/// </remarks>
[ExcludeFromInterception]
public sealed class ClientPhysicsSystem : IHostedService, IDisposable
{
    /// <summary>Behind by more ticks than this (a hitch, a fresh clock), the client skips ahead instead of catching up.</summary>
    private const u64 MaxCatchUpSteps = 5;

    /// <summary>States older than this many ticks are moved forward only this far; past it a guess is worse than a glide.</summary>
    private const u64 MaxLeadTicks = 10;

    private const f32 GroundHalfExtent = 4096;

    /// <summary>How many chunks around the camera the client simulates contacts in; inside the 16 it loads.</summary>
    public const i32 SimulationChunks = 12;

    /// <summary>Bodies are checked against the simulation radius every this many steps.</summary>
    private const u64 RefreshModesEvery = 10;

    private readonly NClientEcsWorld _world;
    private readonly ClientNetworkManager _network;
    private readonly Scene _scene;
    private readonly ICamera _camera;
    private readonly ILogger<ClientPhysicsSystem> _logger;
    private readonly PeriodicUpdater? _updater;
    private readonly IAssetSource? _assets;
    private readonly EcsPhysics _physics;
    private readonly ClientDestruction? _destruction;
    private readonly WalkingPlayer? _player;
    private readonly PoseSmoothing _smoothing = new();
    private PeriodicUpdater.UpdateHandle? _updateHandle;
    private CancellationTokenSource? _levelLoad;
    private string? _levelName;
    private u64 _levelRevision;
    private LevelColliderSet? _pendingLevel;
    private u64 _tick;

    public ClientPhysicsSystem(NClientEcsWorld world, ClientNetworkManager network, Scene scene, ICamera camera,
        ILogger<ClientPhysicsSystem> logger, PeriodicUpdater? updater = null, IAssetSource? assets = null,
        ClientDestruction? destruction = null, WalkingPlayer? player = null)
    {
        _world = world;
        _network = network;
        _scene = scene;
        _camera = camera;
        _logger = logger;
        _updater = updater;
        _assets = assets;
        _physics = new EcsPhysics(world, world.DeletedBodies, logger)
        {
            HoldBodiesAtRest = true,
            Corrections = [],
            SkipBody = world.IsOwnEntity,
        };
        network.GameLogic.OnOwnEntityChanged += _physics.RebuildBody;
        _destruction = destruction;
        _player = player;
        destruction?.Attach(_physics);
        _physics.SetStaticWorld(
        [
            new StaticCollider(ConvexHull.Box(new Vector3(GroundHalfExtent, 1, GroundHalfExtent)),
                new RigidTransform(new Vector3(0, -1, 0), Quaternion.Identity), SurfaceMaterials.Get(SurfaceMaterial.Stone),
                "ground"),
        ]);
    }

    public PhysicsWorld Physics => _physics.Physics;

    /// <inheritdoc cref="EcsPhysics.TryGetEntity"/>
    public bool TryGetEntity(BodyId body, out EntityId entity) => _physics.TryGetEntity(body, out entity);

    /// <summary>The level collision in use, or null while the stand-in ground is.</summary>
    public LevelColliderSet? Level { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _updateHandle = _updater?.RegisterUpdate(UpdateCycle.Update, Update);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _network.GameLogic.OnOwnEntityChanged -= _physics.RebuildBody;
        _updateHandle?.Dispose();
        _updateHandle = null;
        _levelLoad?.Cancel();
    }

    public void Update(UpdateInfo info)
    {
        FollowLevel();
        using var sync = _world.Sync.EnterScope();
        TakeLevel();
        StepBodies();
        // At the pace of the picture, not of the ticks, so that walking is smooth.
        if (_player?.Exists == true) _player.Step(Physics, MathF.Min(info.DeltaTime, 0.1f));
    }

    private void TakeLevel()
    {
        if (Interlocked.Exchange(ref _pendingLevel, null) is not { } level) return;
        var triangles = _physics.SetStaticWorld(level.Colliders, level.Volumes);
        Level = level;
        _logger.LogInformation("Level {Level} collides: {Colliders} meshes, {Triangles} triangles",
            _levelName, level.Colliders.Count, triangles);
    }

    /// <summary>Catches up with the cluster's ticks; without a connection there are none, and no bodies.</summary>
    private void StepBodies()
    {
        if (_network.GlobalTicks is not { } schedule)
        {
            _tick = 0;
            return;
        }

        var now = schedule.TickAt(Stopwatch.GetTimestamp());
        if (now == 0) return;
        if (_tick == 0 || now < _tick || now - _tick > MaxCatchUpSteps) _tick = now - 1;
        var deltaTime = (f32)schedule.Interval.TotalSeconds;

        _physics.Focus = _camera.View.Position;
        if (_world.Grid is { } grid)
        {
            var chunk = grid.GridInfo.ChunkSize;
            _physics.SimulationRadius = SimulationChunks * (f32)Math.Max(chunk.X, chunk.Z);
        }

        // What arrived since the last step describes the start of LatestStateTick; this world is at _tick.
        var stateTick = _network.GameLogic.LatestStateTick;
        var lag = stateTick == 0 || stateTick >= _tick ? 0 : Math.Min(_tick - stateTick, MaxLeadTicks);
        _physics.Lead = lag * deltaTime;
        _destruction?.BeforeStep();
        var stepped = _tick < now;
        for (; _tick < now; _tick++)
        {
            if (_tick % RefreshModesEvery == 0) _physics.RefreshModes();
            _physics.StepAll(deltaTime);
            _physics.Lead = 0; // taken in by the first step
            _smoothing.Update(_physics.Corrections!, deltaTime);
        }

        // Only after a tick: the draws are interpolated from one tick's poses to the next, so publishing the same poses
        // again on a frame without a tick would restart that and stall the parts.
        if (stepped) _destruction?.AfterStep(_smoothing);
    }

    /// <summary>Loads the collision of the level the scene shows, when that changes or republishes.</summary>
    private void FollowLevel()
    {
        var status = _scene.AssetLevel;
        if (status is null || _assets is null) return;
        if (status.Level == _levelName && status.Revision == _levelRevision) return;
        var name = _levelName = status.Level;
        _levelRevision = status.Revision;
        _levelLoad?.Cancel();
        var load = _levelLoad = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                Volatile.Write(ref _pendingLevel, await LevelColliders.LoadAsync(_assets, name, token: load.Token));
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Level {Level} has no collision here: it could not be loaded; a flat ground stands in",
                    name);
            }
        }, CancellationToken.None);
    }
}
