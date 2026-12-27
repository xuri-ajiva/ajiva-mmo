using Engine.Common.Core.Networking.Rpc;

namespace Engine.Common.Core.Rpc;

/// <summary>Which side implements a negotiated system (the other side calls it).</summary>
[Flags]
public enum RpcSystemSideFlags : u8
{
    None = 0,
    ClientHasImple = 1,
    ServerHasImple = 2,
    Both = ClientHasImple | ServerHasImple,
}

public record struct SystemMappings(u32 Id, RpcSystemId SystemId, RpcSystemSideFlags Flags);
