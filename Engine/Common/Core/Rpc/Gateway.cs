using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.SpacialPartitioning;

namespace Engine.Common.Core.Rpc;

// Game client <-> the cluster manager's gateway (entry) port.

/// <summary>Served by the cluster manager's gateway to <c>Public</c> and <c>Management</c> peers.</summary>
[RpcSystem("gateway", 1)]
public interface IGateway : IRpcSystem
{
    /// <summary>
    /// The client wants to play. The gateway answers on <see cref="IGatewayClient"/> with the level and the game
    /// servers, and sends the server list again whenever it changes.
    /// </summary>
    void Join(Guid clientId);
}

/// <summary>Implemented by game clients; called by the gateway after <see cref="IGateway.Join"/>.</summary>
[RpcSystem("gateway.client", 2)]
public interface IGatewayClient : IRpcSystem
{
    /// <param name="worldSeed">What is generated anew for each cluster comes from it; the servers have the same.</param>
    void LoadLevel(string levelName, SpacialGridInfo gridInfo, u64 worldSeed);

    /// <summary>The full list of game servers to connect to, as Link addresses (<c>host:port</c> means QUIC).</summary>
    void ServerList(string[] endpoints);
}

/// <summary>
/// Served by the cluster manager's gateway to <c>Public</c> and <c>Management</c> peers: its clock, the one every
/// worker's ticks follow, so a client knows which global tick it is (to schedule something for a tick, or to ask a
/// worker to trace one). Answered as the request arrives.
/// </summary>
[RpcSystem("gateway.clock", 1, Dispatch = RpcDispatch.OnArrival)]
public interface IGatewayClock : IRpcSystem
{
    /// <summary>Answered at once with <see cref="IGatewayClockClient.Sample"/> on the same connection.</summary>
    /// <param name="clientSentNs">The client's clock when it asked; echoed back.</param>
    void RequestSample(i64 clientSentNs);
}

/// <summary>
/// Implemented by game clients: the answer to <see cref="IGatewayClock.RequestSample"/>, taken as it arrives so the
/// frame loop doesn't add to the measured round trip.
/// </summary>
[RpcSystem("gateway.clock.client", 1, Dispatch = RpcDispatch.OnArrival)]
public interface IGatewayClockClient : IRpcSystem
{
    /// <param name="managerNs">The cluster manager's clock when it answered.</param>
    /// <param name="tickZeroNs">When the cluster's tick 0 is scheduled, on the manager's clock.</param>
    void Sample(i64 clientSentNs, i64 managerNs, i64 tickZeroNs, i64 tickIntervalNs);
}
