using System.Numerics;
using Engine.Common.Core;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.Systems;
using Engine.Interception;
using Engine.Server.Core.Config;
using Engine.Server.Core;
using Engine.Server.GameServer;

namespace Engine.Server.GameServer.Systems;

/// <summary>
/// Runs <see cref="EcsPhysics"/> for the worker's entities, on its static world, and decides which bodies clients get.
/// </summary>
/// <remarks>
/// <para>The static world is the level's collision geometry near the worker's region (<see cref="ServerConfiguration.Level"/>),
/// loaded from the asset server in the background. Until it is there, or without a level, a flat ground stands in. The
/// entities the level starts with come with it, those in the worker's region.</para>
/// <para>Physics writes poses and velocities quietly (<see cref="ComponentStore{T}.EditQuietly"/>): clients run the same
/// physics, so a body only goes out when they can't know what it does (P5). It is marked as changed when it wakes, falls
/// asleep, hits something (<see cref="PhysicsWorld.Impacts"/>), or enters another chunk (the grid must move it, and
/// the new chunk's viewers need it), and as a correction now and then, staggered by entity and often while it touches
/// something (<see cref="CorrectionIntervals"/>). Edits by others are
/// marked by them; physics' own marks show up as changes too, and are told apart by value.</para>
/// <para>Sleeping and static bodies cost nothing per tick and send nothing.</para>
/// </remarks>
[ExcludeFromInterception]
public sealed class PhysicsSystem : IServerSystem, IAssetRevisionListener
{
    /// <summary>The stand-in ground's top, at y = 0, under the worker's region.</summary>
    private const f32 GroundTop = 0;
    private const f32 MaxGroundHalfExtent = 4096;

    /// <summary>Corrections for all awake bodies that touch something together, about 20 KB/s to a player who sees every one of them.</summary>
    private const f32 CorrectionsPerSecond = 500;

    private sealed record PendingLevel(string Name, LevelColliderSet Colliders, bool ClearEntities, LevelEntities? Entities);

    private readonly NServerEcs _world;
    private readonly ILogger<PhysicsSystem> _logger;
    private readonly GameServerInstanceConfig _config;
    private readonly IAssetSource? _assets;
    private readonly EcsPhysics _ecs;
    private readonly TriggerWatch _triggers;
    private readonly Action _tickLocked;
    private readonly Lock _levelLock = new();

    /// <summary>Awake bodies that touched something in the step before.</summary>
    private i32 _touching;
    private string? _levelName;
    private AssetId _levelRoot;
    private IReadOnlySet<AssetId> _loadedAssets = new HashSet<AssetId>();
    private CancellationTokenSource? _levelLoad;
    private PendingLevel? _pendingLevel;

    /// <summary>Asked for with a level that hasn't loaded yet; the load that replaces it has to do it instead.</summary>
    private bool _clearWithNextLevel;

    /// <summary>The last load failed: any new revision may have what it lacked.</summary>
    private bool _loadFailed;

    /// <summary>What the level's entities were made from, and those of them that are still this worker's.</summary>
    private IReadOnlySet<BlobHash> _levelContent = new HashSet<BlobHash>();
    private readonly List<EntityId> _levelEntities = [];

    private u64 _steps;
    private PhysicsSyncStats _stats;
    private f32 _deltaTime;

    /// <param name="server">Names the level to load; without it the stand-in ground stays.</param>
    /// <param name="assets">Where the level comes from; null when the worker has no asset server.</param>
    /// <param name="triggers">Hear what goes into the level's triggers. They can't take this system as a dependency.</param>
    public PhysicsSystem(NServerEcs world, GameServerInstanceConfig config, ILogger<PhysicsSystem> logger,
        ServerConfiguration? server = null, IAssetSource? assets = null, IEnumerable<ITriggerListener>? triggers = null)
    {
        _world = world;
        _logger = logger;
        _config = config;
        _levelName = string.IsNullOrWhiteSpace(config.Level) ? server?.Level : config.Level;
        if (_levelName is not null) _levelRoot = LevelColliders.LevelAssetId(_levelName);
        _assets = assets;
        _ecs = new EcsPhysics(world, world.DeletedBodies, logger) { IsMirror = world.Mirrors.Contains };
        _triggers = new TriggerWatch(_ecs, [.. triggers ?? []], world.Mirrors.Contains);
        _tickLocked = TickLocked;
        _ecs.SetStaticWorld(Ground(config));
    }

    public PhysicsWorld Physics => _ecs.Physics;

    /// <summary>Shapes of bodies made of pieces, such as parts of destructibles; see <see cref="EcsPhysics.Shapes"/>.</summary>
    public IBodyShapes? Shapes
    {
        get => _ecs.Shapes;
        set => _ecs.Shapes = value;
    }

    /// <summary>What the last step marked for sending, by reason.</summary>
    public PhysicsSyncStats LastStep => _stats;

    /// <summary>
    /// How many ticks apart an awake body's corrections are; a sleeping one gets none.
    /// <para>One that touches something: as often as <see cref="CorrectionsPerSecond"/> for all <paramref name="touching"/>
    /// ones allows, between 0.1 s and 30 s. A tumbling pile goes its own way on a client within a few tenths of a second,
    /// and must be put right before that shows.</para>
    /// <para>One in free flight: every 5 s with up to 1000 awake bodies, growing to 30 s at 20000.</para>
    /// </summary>
    public static (u64 Touching, u64 Free) CorrectionIntervals(i32 touching, i32 awake, f32 deltaTime)
    {
        return (Ticks(Math.Clamp(touching / CorrectionsPerSecond, 0.1f, 30)),
            Ticks(5 + 25 * Math.Clamp((awake - 1000) / 19000f, 0, 1)));

        u64 Ticks(f32 seconds) => (u64)Math.Max(1, MathF.Round(seconds / deltaTime));
    }

    /// <summary>The level geometry in use, or null while the stand-in ground is.</summary>
    public LevelColliderSet? Level { get; private set; }

    public Task StartAsync(CancellationToken token = default)
    {
        if (_assets is not null) _assets.Follow(this);
        string? initial;
        lock (_levelLock) initial = _levelName;
        if (initial is null) return Task.CompletedTask;
        if (_assets is null)
        {
            _logger.LogWarning("Level {Level} has no collision here: the worker has no asset server; a flat ground stands in",
                initial);
            return Task.CompletedTask;
        }

        StartLevelLoad(initial, clearEntities: false);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken token = default)
    {
        _assets?.Unfollow(this);
        lock (_levelLock)
        {
            _levelLoad?.Cancel();
            _levelLoad?.Dispose();
            _levelLoad = null;
        }

        return Task.CompletedTask;
    }

    /// <summary>Replaces the static world with <paramref name="level"/> at the start of the next tick.</summary>
    /// <param name="entities">
    /// Replace those of the level before, unless they are the same: then the ones that are there stay as players left
    /// them. Null changes none.
    /// </param>
    public void UseLevel(LevelColliderSet level, string? levelName = null, bool clearEntities = false, LevelEntities? entities = null)
    {
        lock (_levelLock)
        {
            // One that no tick has taken yet is skipped, but not what it was to clear.
            clearEntities |= _pendingLevel is { ClearEntities: true };
            _pendingLevel = new PendingLevel(levelName ?? _levelName ?? "(set directly)", level, clearEntities, entities);
        }
    }

    private PendingLevel? TakePendingLevel()
    {
        if (Volatile.Read(ref _pendingLevel) is null) return null;
        lock (_levelLock)
        {
            var pending = _pendingLevel;
            _pendingLevel = null;
            return pending;
        }
    }

    /// <summary>Loads <paramref name="levelName"/> in the background and swaps it in on the next tick once ready.</summary>
    public void LoadLevel(string levelName, bool clearEntities = false)
    {
        if (string.IsNullOrWhiteSpace(levelName)) return;
        if (_assets is null)
        {
            _logger.LogWarning("Level {Level} cannot be loaded: the worker has no asset server", levelName);
            return;
        }

        StartLevelLoad(levelName, clearEntities);
    }

    public void OnRevision(u64 revision, IReadOnlySet<AssetId>? changed)
    {
        string? name;
        lock (_levelLock)
        {
            name = _levelName;
            if (name is null) return;
            if (!_loadFailed && changed is not null && !changed.Contains(_levelRoot) && !changed.Overlaps(_loadedAssets))
                return;
        }

        StartLevelLoad(name, clearEntities: false);
    }

    private void StartLevelLoad(string levelName, bool clearEntities)
    {
        if (_assets is null) return;
        CancellationToken token;
        lock (_levelLock)
        {
            _clearWithNextLevel |= clearEntities;
            _loadFailed = false;
            _levelName = levelName;
            _levelRoot = LevelColliders.LevelAssetId(levelName);
            _levelLoad?.Cancel();
            _levelLoad?.Dispose();
            _levelLoad = new CancellationTokenSource();
            token = _levelLoad.Token;
        }

        _ = Task.Run(() => LoadLevelAsync(levelName, _assets, token), CancellationToken.None);
    }

    private async Task LoadLevelAsync(string levelName, IAssetSource assets, CancellationToken token)
    {
        try
        {
            var (min, max) = RegionBounds(_config, margin: 1);
            var level = await LevelColliders.LoadAsync(assets, WorldRoot.Of(levelName, _config.WorldSeed), InRegion, token);
            foreach (var problem in level.Problems) _logger.LogError("Level {Level} has no collision in {Problem}", levelName, problem);
            foreach (var generated in level.Generated) _logger.LogInformation("Level {Level} is generated in {Generated}", levelName, generated);
            var entities = await LoadEntitiesAsync(levelName, assets, InRegion, token);
            lock (_levelLock)
            {
                if (token.IsCancellationRequested) return;
                _loadedAssets = level.ClosureAssets.Union(entities?.Assets ?? new HashSet<AssetId>()).ToHashSet();
                _loadFailed = entities is null;
                UseLevel(level, levelName, _clearWithNextLevel, entities);
                _clearWithNextLevel = false;
            }

            bool InRegion(Vector3 lower, Vector3 upper) =>
                lower.X <= max.X && upper.X >= min.X && lower.Z <= max.Y && upper.Z >= min.Y;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            lock (_levelLock)
            {
                if (token.IsCancellationRequested) return;
                _loadFailed = true;
            }

            _logger.LogError(e, "Level {Level} could not be loaded; this region stays as it was until the next revision", levelName);
        }
    }

    /// <returns>Null if they can't be loaded; the level is there without them then.</returns>
    private async Task<LevelEntities?> LoadEntitiesAsync(string levelName, IAssetSource assets,
        Func<Vector3, Vector3, bool> inRegion, CancellationToken token)
    {
        try
        {
            var entities = await LevelEntities.LoadAsync(assets, WorldRoot.Of(levelName, _config.WorldSeed), inRegion, token);
            foreach (var problem in entities.Problems) _logger.LogError("Level {Level} starts without {Problem}", levelName, problem);
            return entities;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger.LogError(e, "Level {Level} starts without its entities: they could not be loaded", levelName);
            return null;
        }
    }

    public void Tick(UpdateInfo info) => Step(info.DeltaTime);

    public void Step(f32 deltaTime)
    {
        using var trace = Instrumentation.NamedTrace("PhysicsSystem.Step");
        _deltaTime = deltaTime;
        _world.DoLocked(_tickLocked);
    }

    private void TickLocked()
    {
        if (TakePendingLevel() is { } pending)
        {
            if (pending.ClearEntities) ClearOwnedEntities();
            var level = pending.Colliders;
            var triangles = _ecs.SetStaticWorld(level.Colliders, level.Volumes, level.Matrix);
            Level = level;
            _logger.LogInformation(
                "Level {Level} collides: {Colliders} meshes, {Triangles} triangles near this region ({Skipped} instances left out), revision {Revision}",
                pending.Name, level.Colliders.Count, triangles, level.Skipped, level.Revision);
            if (pending.Entities is { } entities) ReplaceLevelEntities(pending.Name, entities, pending.ClearEntities);
        }

        _world.Grips.Step(_deltaTime);
        _ecs.SyncIn();
        var physics = _ecs.Physics;
        physics.Step(_deltaTime);
        _steps++;
        _stats = default;

        var intervals = CorrectionIntervals(_touching, physics.AwakeCount, _deltaTime);
        _touching = 0;
        for (var i = 0; i < physics.AwakeCount; i++)
        {
            var body = physics.AwakeBody(i);
            if (!_ecs.WriteBack(body, quiet: true, out var entity)) continue;
            if (_world.Mirrors.Contains(entity)) continue; // its owner tells players about it
            var touches = physics.Get(body).IsTouching;
            if (touches) _touching++;
            var interval = touches ? intervals.Touching : intervals.Free;
            var due = ((u64)(u32)entity.Index + _steps) % interval == 0;
            if (due) _stats.Corrections++;
            if (ChangedChunk(entity) || due) _ecs.MarkChanged(entity);
        }

        foreach (var body in physics.FellAsleep)
        {
            if (!_ecs.WriteBack(body, quiet: true, out var entity)) continue;
            _ecs.MarkChanged(entity);
            _stats.FellAsleep++;
        }

        foreach (var body in physics.WokeUp)
        {
            if (!_ecs.TryGetEntity(body, out var entity)) continue;
            _ecs.MarkChanged(entity);
            _stats.WokeUp++;
        }

        foreach (ref readonly var impact in physics.Impacts)
        {
            MarkHit(physics, impact.A);
            MarkHit(physics, impact.B);
        }

        _triggers.Update(Level?.Triggers ?? []);

        foreach (var body in physics.Discarded)
        {
            if (!_ecs.TryGetEntity(body, out var entity) || _world.Mirrors.Contains(entity)) continue; // its owner deletes it
            _world.DeleteEntity(entity);
            _stats.Discarded++;
        }

        _ecs.EndStep();
    }

    /// <summary>Clients may have worked out something else for a body that hit something.</summary>
    private void MarkHit(PhysicsWorld physics, BodyId body)
    {
        if (physics.Get(body).Type != BodyType.Dynamic || !_ecs.TryGetEntity(body, out var entity)) return;
        _ecs.MarkChanged(entity);
        _stats.Impacts++;
    }

    /// <remarks>
    /// One that went to another worker in the meantime is no longer known here, and stays there. Of a prefab that lies
    /// across a border every worker creates the entities on its side: none has to be handed over to a worker that
    /// may be about to clear its world for the same level.
    /// </remarks>
    private void ReplaceLevelEntities(string level, LevelEntities next, bool cleared)
    {
        if (!cleared && next.Content.SetEquals(_levelContent)) return;
        foreach (var entity in _levelEntities) _world.DeleteEntity(entity);
        _levelEntities.Clear();
        _levelContent = next.Content;
        foreach (var (spawn, prefab) in next.Spawns)
        {
            foreach (var entity in PrefabSpawner.Spawn(_world, prefab, spawn.Position, spawn.Rotation, _world.GroupAt(spawn.Position),
                         spawn.Scale, spawn.Components, wanted: InRegion))
            {
                _world.Place(entity);
                _levelEntities.Add(entity);
            }
        }

        _logger.LogInformation("Level {Level} starts with {Entities} entities in this region", level, _levelEntities.Count);

        bool InRegion(Position position)
        {
            _world.ChunkFor(position, out var outside);
            return !outside;
        }
    }

    private void ClearOwnedEntities()
    {
        var toDelete = new List<EntityId>();
        foreach (var entity in _world.Query(_world.Position))
        {
            if (!_world.Mirrors.Contains(entity))
                toDelete.Add(entity);
        }

        foreach (var entity in toDelete)
            _world.DeleteEntity(entity);
    }

    /// <summary>
    /// Whether physics moved the entity out of the chunk the grid has it in; the grid only sees marked moves. Also notes
    /// one that is outside this server's region.
    /// </summary>
    private bool ChangedChunk(EntityId entity)
    {
        if (!_world.Spacial.TryGet(entity, out var place)) return false;
        var position = _world.Position.Get(entity);
        var chunk = _world.ChunkFor(position, out var outside);
        if (outside) _world.Strays.Add(entity);
        if (place.CurrentChunk == chunk) return false;
        _stats.ChunkChanges++;
        return true;
    }

    /// <summary>The region's ground-plane bounds (x, z), grown by <paramref name="margin"/> chunks.</summary>
    private static (Vector2 Min, Vector2 Max) RegionBounds(GameServerInstanceConfig config, i32 margin)
    {
        var area = config.InitialRegion.Area;
        var chunk = config.GridInfo.ChunkSize;
        var grow = new Vector2(chunk.X, chunk.Z) * margin;
        return (new Vector2(area.Min.X * (f32)chunk.X, area.Min.Z * (f32)chunk.Z) - grow,
            new Vector2(area.Max.X * (f32)chunk.X, area.Max.Z * (f32)chunk.Z) + grow);
    }

    /// <summary>A flat stone box under the region, top at y = 0, standing in for the level.</summary>
    private static StaticCollider[] Ground(GameServerInstanceConfig config)
    {
        var (min, max) = RegionBounds(config, margin: 1);
        var center = (min + max) / 2;
        // Larger boxes lose precision in the contact maths; regions beyond this get ground only near their middle.
        var half = Vector2.Min((max - min) / 2, new Vector2(MaxGroundHalfExtent));
        if (half.X <= 0 || half.Y <= 0) return [];
        return
        [
            new StaticCollider(ConvexHull.Box(new Vector3(half.X, 1, half.Y)),
                new RigidTransform(new Vector3(center.X, GroundTop - 1, center.Y), Quaternion.Identity),
                SurfaceMaterials.Get(SurfaceMaterial.Stone), "ground"),
        ];
    }
}

/// <summary>
/// How many bodies a physics step marked for sending, by reason; a body can count under several. And how many it
/// deleted, because they entered a volume that does that.
/// </summary>
public record struct PhysicsSyncStats(i32 Corrections, i32 FellAsleep, i32 WokeUp, i32 Impacts, i32 ChunkChanges, i32 Discarded)
{
    public readonly i32 Total => Corrections + FellAsleep + WokeUp + Impacts + ChunkChanges;

    public static PhysicsSyncStats operator +(PhysicsSyncStats a, PhysicsSyncStats b) => new(a.Corrections + b.Corrections,
        a.FellAsleep + b.FellAsleep, a.WokeUp + b.WokeUp, a.Impacts + b.Impacts, a.ChunkChanges + b.ChunkChanges, a.Discarded + b.Discarded);
}
