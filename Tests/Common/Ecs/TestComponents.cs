using Engine.Common.Core.Ecs;
using MemoryPack;

namespace Tests.Common.Ecs;

[EcsComponent(Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Frozen;

/// <summary>Holds a reference, so it goes through MemoryPack and its values differ in length.</summary>
[MemoryPackable]
[EcsComponent(Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Title
{
    public string? Text;
}

[EcsComponent(Scope = ComponentScope.Client)]
public partial struct ClientOnly
{
    public i32 Value;
}

[EcsComponent]
public partial struct LocalReference
{
    public object? Value;
}

[EcsComponent(Storage = ComponentStorage.Dense, Sync = ComponentSync.Workers)]
public partial struct DenseNumber
{
    public i32 Value;
}

[EcsComponent(Sync = ComponentSync.Workers)]
public partial struct SparseNumber
{
    public i32 Value;
}
