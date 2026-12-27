using MemoryPack;

namespace Engine.Common.Core.SpacialPartitioning;

/// <summary>
/// Identifies a server in the cluster. Shared with clients because it is part of <see cref="Engine.Common.Core.Ecs.NetEntId"/>.
/// </summary>
[MemoryPackable]
public readonly partial record struct ServerId(u16 Value)
{
    public static readonly ServerId Invalid = new(0);
    public override string ToString() => $"Server({Value})";

    public static implicit operator u16(ServerId serverId) => serverId.Value;
    public static implicit operator ServerId(u16 value) => new(value);
}
