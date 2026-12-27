using Engine.Common.Core.Ecs;
using Engine.Server.Core.Management;

namespace Engine.Server.GameServer.Management;

/// <summary>
/// Changes that a tool makes to one of this worker's entities (<see cref="Engine.Server.Core.Rpc.IWorkerSpawn.SetComponent"/>).
/// Systems and players notice them like any other change. Call under the world lock.
/// </summary>
public static class LiveEntityEdits
{
    /// <returns>Why nothing changed, or null.</returns>
    public static string? Set(NServerEcs world, EntityId entity, ComponentTypeId component, ReadOnlySpan<u8> data)
    {
        if (ComponentTypes.Find(component) is not { } type) return $"This worker has no component {component}.";
        if ((WhyNotEdit(world, entity) ?? LiveEdits.WhyNotSet(type)) is { } reason) return reason;
        try
        {
            type.Set(world, entity, data);
            return null;
        }
        catch (InvalidDataException e)
        {
            return e.Message;
        }
    }

    /// <inheritdoc cref="Set"/>
    public static string? Remove(NServerEcs world, EntityId entity, ComponentTypeId component)
    {
        if (ComponentTypes.Find(component) is not { } type) return $"This worker has no component {component}.";
        if ((WhyNotEdit(world, entity) ?? LiveEdits.WhyNotRemove(type)) is { } reason) return reason;
        return world.FindStore(type)?.Remove(entity) == true ? null : $"It has no {type.Name}.";
    }

    /// <inheritdoc cref="Set"/>
    public static string? Delete(NServerEcs world, EntityId entity)
    {
        if (WhyNotEdit(world, entity) is { } reason) return reason;
        if (world.Players.Contains(entity)) return "It is a player.";
        world.DeleteEntity(entity);
        return null;
    }

    private static string? WhyNotEdit(NServerEcs world, EntityId entity)
    {
        if (!world.IsAlive(entity)) return "It doesn't exist (any more).";
        return world.Mirrors.Contains(entity) ? "It is another worker's." : null;
    }
}
