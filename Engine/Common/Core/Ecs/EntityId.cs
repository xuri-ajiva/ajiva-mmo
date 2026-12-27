using Engine.Common.Core.SpacialPartitioning;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>
/// An entity of one <see cref="EcsWorld"/>. The index is reused after the entity is deleted, the generation is not, so
/// an id that outlives its entity never finds the next one: every store and <see cref="EcsWorld.IsAlive"/> reject it.
/// </summary>
/// <param name="Generation">Odd for every id a world hands out; <c>default</c> is never a living entity.</param>
[ExcludeFromInterception]
public readonly record struct EntityId(i32 Index, u32 Generation)
{
    public static EntityId Invalid => default;
    public override string ToString() => $"Entity({Index}:{Generation})";
}

/// <summary>An entity as other processes name it: <paramref name="Entity"/> is <paramref name="Server"/>'s own id.</summary>
[ExcludeFromInterception]
public readonly record struct NetEntId(ServerId Server, EntityId Entity)
{
    public override string ToString() => $"NetEnt({Server.Value}:{Entity.Index}:{Entity.Generation})";
}
