using Common.Networking.Rpc;
using Common.SpacialPartitioning;
using Server.Common.SpacialPartitioning;

namespace Server.Common.Rpc;

// Cluster manager <-> workers and tools, on the cluster manager's management port. Game clients never get these.

/// <summary>Served by the cluster manager to <c>Cluster</c> peers: a worker joins the cluster.</summary>
[RpcSystem("cluster.registry", 2)]
public interface IClusterRegistry : IRpcSystem
{
    /// <summary>
    /// The worker answers <see cref="IClusterWorker.Init"/> on the same connection with its id and region.
    /// <paramref name="clientTimestamp"/> is the worker's <c>Stopwatch</c> timestamp, echoed back for tick sync.
    /// </summary>
    void Register(string name, i64 clientTimestamp);

    /// <summary>
    /// The worker's game instance runs: players connect to <paramref name="gamePort"/>, tools to
    /// <paramref name="managementPort"/>. Sent again after every <see cref="IClusterWorker.Init"/>, because each
    /// game instance has its own ports.
    /// </summary>
    void Ready(i32 gamePort, i32 managementPort);
}

/// <summary>Served by the cluster manager to <c>Cluster</c> and <c>Management</c> peers: watch the cluster.</summary>
[RpcSystem("cluster.observation", 1)]
public interface IClusterObservation : IRpcSystem
{
    /// <summary>The peer gets the current maps on <see cref="IClusterMapListener"/> now and on every change.</summary>
    void Observe();
}

/// <summary>Implemented by workers; the cluster manager calls it after <see cref="IClusterRegistry.Register"/>.</summary>
[RpcSystem("cluster.worker", 1)]
public interface IClusterWorker : IRpcSystem
{
    void Init(ServerId serverId, SpacialGridInfo gridInfo, RegionAssignment assignment, GlobalTickInfo tickInfo);
}

/// <summary>
/// Implemented by workers and observers. Every call carries the full map, so a receiver can always replace what it
/// has; calls arrive in the order the cluster manager made the changes.
/// </summary>
[RpcSystem("cluster.map", 1)]
public interface IClusterMapListener : IRpcSystem
{
    void ClusterMapUpdate(RegionAssignment[] assignments);
    void ServerMapUpdate(ServerInfo[] servers);
}

public partial record struct GlobalTickInfo(TimeSpan TickInterval, u64 TickServer, i64 TimestampServer, i64 TimestampClient);
