using System.Buffers;
using System.Runtime.CompilerServices;
using Common.Networking;
using Common.Networking.AjivaQuic;
using Common.Networking.Rpc;
using Common.SpacialPartitioning;
using MemoryPack;
using MemoryPack.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetworkPackets;

namespace Common.Rpc;

[RpcSystem("IGatewayServerForClients", 1)]
public partial interface IGatewayServerForClients : IRpcSystem
{
    void Connect(IRpcContext context);
    void Disconnect(IRpcContext context);
}
