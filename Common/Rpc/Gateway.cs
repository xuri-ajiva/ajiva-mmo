using Common.Networking.Rpc;
using Common.SpacialPartitioning;

namespace Common.Rpc;

// Game client <-> the cluster manager's gateway (entry) port.

/// <summary>Served by the cluster manager's gateway to <c>Public</c> and <c>Management</c> peers.</summary>
[RpcSystem("gateway", 1)]
public interface IGateway : IRpcSystem
{
    /// <summary>
    /// The client wants to play. The gateway answers on <see cref="IGatewayClient"/> with the level and the game
    /// servers, and sends the server list again whenever it changes.
    /// </summary>
    void Join(IRpcContext context, Guid clientId);
}

/// <summary>Implemented by game clients; called by the gateway after <see cref="IGateway.Join"/>.</summary>
[RpcSystem("gateway.client", 1)]
public interface IGatewayClient : IRpcSystem
{
    void LoadLevel(string levelName, SpacialGridInfo gridInfo);

    /// <summary>The full list of game servers to connect to, as Link addresses (<c>host:port</c> means QUIC).</summary>
    void ServerList(string[] endpoints);
}
