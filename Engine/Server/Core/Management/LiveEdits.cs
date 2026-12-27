using Engine.Common.Core.Ecs;

namespace Engine.Server.Core.Management;

/// <summary>What tools may change on the entities of a running server. Workers insist on it; tools ask to offer nothing else.</summary>
public static class LiveEdits
{
    /// <summary>Why a tool can't give entities this component or change it, or null if it can.</summary>
    public static string? WhyNotSet(ComponentType type)
    {
        if (type == ComponentTypes.Get<Destructible>() || type == ComponentTypes.Get<LoosePart>())
            return "Its pieces are not part of the component, so only building and cutting change it.";
        if ((type.Sync & ComponentSync.Clients) == 0 || !type.ExistsOn(EcsSide.Server))
            return "It is one process's own, not the entity's.";
        return type.Serializable ? null : "It can't be sent.";
    }

    /// <summary>Why a tool can't take this component from entities, or null if it can.</summary>
    public static string? WhyNotRemove(ComponentType type) => type == ComponentTypes.Get<Position>()
        ? "Every entity is somewhere."
        : WhyNotSet(type);
}
