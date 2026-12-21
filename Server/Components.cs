using System.Numerics;
using Common.Ecs;
using Common.Physics;
using Common.SpacialPartitioning;

namespace Server;

/// <summary>Where an entity is in the <see cref="SpacialGrid"/>. Derived from its position, so it never travels.</summary>
[EcsComponent(Scope = ComponentScope.Server, Storage = ComponentStorage.Dense)]
public partial struct SpacialData
{
    public ChunkCoord CurrentChunk;
}


/// <summary>Which server is authoritative for an entity.</summary>
[EcsComponent(Scope = ComponentScope.Server, Storage = ComponentStorage.Dense)]
public partial struct EntityOwnership
{
    public ServerId OwnerServerId; // Which server owns this entity
    public bool IsProxy; // True if this is a proxy entity from another server
    public bool IsInProxyRange; // True if entity is in proxy range of neighboring servers
    public i64 LastSyncTick; // Last time we received an update (for proxies)
}

/// <summary>On entities that are moving between server regions.</summary>
[EcsComponent(Scope = ComponentScope.Server)]
public partial struct AuthorityTransfer
{
    public ServerId TargetServerId; // Server we're transferring to
    public i64 InitiatedAt; // When the transfer started
    public bool IsTransferring; // Transfer in progress
}
