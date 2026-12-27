using Engine.Client.Renderer.ClientCommon;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Client.Core.LayerSystem;
using Engine.Client.Renderer;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;

namespace Engine.Client.Core.Game;

/// <summary>
/// Client-side game logic using EcsV2 with simple entity management.
/// No spatial partitioning needed since server pre-filters entities within range.
/// </summary>
/// <remarks>Takes <see cref="NClientEcsWorld.Sync"/> for whatever touches the world.</remarks>
public partial class ClientGameLogic : IDisposable
{
    private readonly Scene _scene;
    private readonly Dictionary<NetEntId, EntityId> _networkToEcs = new();
    private readonly Dictionary<EntityId, HashSet<SpatialChunk>> _chunkMembership = new();

    /*public NetEntId? LocalPlayerNetworkId { get; private set; }
    public EntityId? LocalPlayerEntityId { get; private set; }*/
    private readonly PeriodicUpdater.UpdateHandle? _updateHandle;

    private readonly ILogger<ClientGameLogic> _logger;

    public ClientGameLogic(NClientEcsWorld world, Scene scene, ILogger<ClientGameLogic> logger, PeriodicUpdater? updater = null)
    {
        _logger = logger;
        _scene = scene;
        World = world;
        _updateHandle = updater?.RegisterUpdate(UpdateCycle.Update, Update);
    }

    public void Update(UpdateInfo updateInfo)
    {
        using var sync = World.Sync.EnterScope();
        _lastTick = updateInfo.Ticks;
        _time += updateInfo.DeltaTime;
        if (Grid is null) return;
        foreach (var entity in World.Query(World.NetState))
            TryCleanUpEntity(entity);
        // Removing while enumerating a Dictionary is allowed.
        foreach (var (id, renamed) in _renamed)
            if (_time - renamed.At > RenamedMemory) _renamed.Remove(id);
    }

    /// <summary>
    /// How long an entity is known by the name of its last server, in seconds: until everything that server sent
    /// before the handover has arrived.
    /// </summary>
    private const f64 RenamedMemory = 30;

    /// <summary>What entities that changed servers are called now; see <see cref="HandleTransferred"/>.</summary>
    private readonly Dictionary<NetEntId, (NetEntId To, f64 At)> _renamed = [];

    /// <summary>Every handover gives a new name, so following them ends.</summary>
    private NetEntId Current(NetEntId id)
    {
        while (_renamed.TryGetValue(id, out var renamed)) id = renamed.To;
        return id;
    }


    public NClientEcsWorld World { get; }

    public SpacialGrid? Grid => World.Grid;

    public i32 EntityCount => _networkToEcs.Count;
    private u64 _lastTick;

    /// <summary>
    /// How long an entity that moved to a chunk this client has waits for that chunk to add it, in seconds. Runs out
    /// when it moved on to a chunk out of view before that chunk's next update.
    /// </summary>
    private const f64 MovedEntityPatience = 3;

    /// <summary>
    /// The same for a chunk this client doesn't have. Mostly it is out of view, but one that was empty until now comes
    /// a few ticks later, as far chunks are sent less often.
    /// </summary>
    private const f64 UnknownChunkPatience = 0.6;

    private f64 _time;

    private void ClearWorld()
    {
        _logger.LogWarning("Clearing entire world state");
        // Clear all mappings
        _networkToEcs.Clear();
        _renamed.Clear();
        _chunkMembership.Clear();
        LatestStateTick = 0;

        World.ClearAllEntities();
    }

    private void SpecialEntity(NetEntId entId, string reason)
    {
        /*if (entId.Server == 4 && entId.Entity.Value == 1451)
        {
            _logger.LogInformation("Tracking special entity {NetEntId} for reason: {Reason}", entId, reason);
        }*/
    }

    /// <summary>This client's entity for a server's, or <see cref="EntityId.Invalid"/>.</summary>
    public EntityId EntityFor(NetEntId netEntId) => _networkToEcs.TryGetValue(Current(netEntId), out var id) ? id : EntityId.Invalid;

    public NetEntId? GetNetworkId(EntityId ecsEntity)
    {
        using var sync = World.Sync.EnterScope();
        return World.NetState.TryGet(ecsEntity, out var netState) ? netState.Id : null;
    }

    private bool TryHandleLocalEntityDeletion(EntityId entity)
    {
        if (World.NetState.Has(entity))
        {
            World.NetState.Edit(entity).DeletedTick = _lastTick;
            return true;
        }

        const i32 maxFind = 10;
        var i = 0;
        Span<NetEntId> keys = stackalloc NetEntId[maxFind];
        foreach (var keyValuePair in _networkToEcs)
        {
            if (keyValuePair.Value != entity) continue;

            keys[i++] = keyValuePair.Key;
            if (i >= maxFind)
            {
                _logger.LogWarning("Exceeded max find limit when deleting local entity {EntityId}", entity);
                break;
            }
        }

        var res = false;
        for (var j = 0; j < i; j++)
        {
            res |= TryDeleteEntity(entity, keys[j]);
        }

        return res;
    }

    private bool TryMarkEntityForDeletion(EntityId entity, NetEntId netEntId)
    {
        SpecialEntity(netEntId, nameof(TryMarkEntityForDeletion));
        if (World.NetState.Has(entity))
        {
            World.NetState.Edit(entity).DeletedTick = _lastTick;
        }
        else
        {
            return TryDeleteEntity(entity, netEntId);
        }

        SpecialEntity(netEntId, "Deletion marked");
        return true;
    }

    private bool TryResurrectEntity(NetEntId netId, out EntityId id)
    {
        SpecialEntity(netId, nameof(TryResurrectEntity));
        if (!_networkToEcs.TryGetValue(netId, out id) || !World.NetState.Has(id))
        {
            SpecialEntity(netId, "No existing entity to resurrect");
            return false;
        }

        ref var state = ref World.NetState.Edit(id);
        state.DeletedTick = null;
        state.GoneAt = null;
        state.CreatedTick = _lastTick;

        state.GhostChunk = null;
        return true;
    }

    private void AddChunkEntity(SpatialChunk chunk, EntityId id)
    {
        if (!_chunkMembership.TryGetValue(id, out var chunks))
            _chunkMembership[id] = chunks = new(ReferenceEqualityComparer.Instance);
        // Keep server ordering for positional updates, without duplicate delta additions.
        if (chunks.Add(chunk))
            chunk.Add(id, World.Version);
    }

    /// <param name="patience">How long another chunk may take to add it, in seconds; 0 if it no longer exists.</param>
    private void RemoveChunkEntity(SpatialChunk chunk, EntityId id, f64 patience = 0)
    {
        chunk.Remove(id, World.Version);
        if (!_chunkMembership.TryGetValue(id, out var chunks)) return;
        chunks.Remove(chunk);
        if (chunks.Count != 0) return;
        _chunkMembership.Remove(id);
        if (patience > 0 && World.NetState.Has(id))
            World.NetState.Edit(id).GoneAt = _time + patience;
        else if (World.NetState.TryGet(id, out var state))
            TryMarkEntityForDeletion(id, state.Id);
    }


    private bool TryCleanUpEntity(EntityId entityId)
    {
        ref readonly var netState = ref World.NetState.Get(entityId);
        if (netState.GoneAt is { } goneAt && _time > goneAt)
            return TryDeleteEntity(entityId, netState.Id);
        if (!netState.DeletedTick.HasValue || netState.DeletedTick.Value + 2 >= _lastTick) return false;
    
        return TryDeleteEntity(entityId, netState.Id);
    }


    private bool TryDeleteEntity(EntityId id, NetEntId netId)
    {
        SpecialEntity(netId, nameof(TryDeleteEntity));

        if (_chunkMembership.Remove(id, out var chunks))
            foreach (var chunk in chunks)
            {
                chunk.Remove(id, World.Version);
            }
        _networkToEcs.Remove(netId, out var entity);
        Debug.Assert(entity == id, "EntityId mismatch on deletion");
        World.DeleteEntity(id);
        return true;
    }

    /// <summary>Brings back the entity if it is still being deleted, otherwise creates it.</summary>
    private EntityId AddEntity(NetEntId netEntId)
    {
        netEntId = Current(netEntId);
        return TryResurrectEntity(netEntId, out var id) ? id : CreateEntity(netEntId);
    }

    private EntityId CreateEntity(NetEntId netEntId)
    {
        SpecialEntity(netEntId, nameof(CreateEntity));

        if (_networkToEcs.TryGetValue(netEntId, out var id))
        {
            SpecialEntity(netEntId, "Entity already exists for this NetEntId, returning existing entity");
            return id;
        }

        Debug.Assert(!_networkToEcs.ContainsKey(netEntId), "Entity with the same NetEntId already exists.");
        // Store network -> ECS mapping
        var entity = World.CreateEntity();
        _networkToEcs.Add(netEntId, entity);
        World.NetState.Set(entity, new NetState { Id = netEntId, CreatedTick = _lastTick });
        return entity;
    }

    [MemberNotNullWhen(true, nameof(Grid))]
    private bool GridCheck()
    {
        if (Grid is null)
        {
            _logger.LogWarning("Spatial grid not initialized. Cannot process chunk load.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Removes every entity but keeps the level's grid, so the chunk loads that follow (from a replay, or from servers
    /// after a rejoin) fill it again.
    /// </summary>
    public void ClearEntities()
    {
        using var sync = World.Sync.EnterScope();
        var gridInfo = Grid?.GridInfo;
        ClearWorld();
        if (gridInfo is { } info)
            World.InitGrid(info);
    }

    public void InitializeSpacialGrid(SpacialGridInfo gridInfo)
    {
        using var sync = World.Sync.EnterScope();
        if (Grid?.GridInfo == gridInfo) return;
        ClearWorld();
        World.InitGrid(gridInfo);
    }

    public void Dispose()
    {
        _updateHandle?.Dispose();
    }
}
