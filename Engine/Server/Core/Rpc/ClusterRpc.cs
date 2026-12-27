using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.SpacialPartitioning;

namespace Engine.Server.Core.Rpc;

// Cluster manager <-> workers and tools, on the cluster manager's management port. Game clients never get these.

/// <summary>Served by the cluster manager to <c>Cluster</c> peers: a worker joins the cluster.</summary>
[RpcSystem("cluster.registry", 3)]
public interface IClusterRegistry : IRpcSystem
{
    /// <summary>The manager answers <see cref="IClusterWorker.Init"/> on the same connection with the id and region.</summary>
    void Register(string name);

    /// <summary>
    /// The worker's game instance runs, on ticks synced with the manager (<see cref="IClusterClock"/>): players connect
    /// to <paramref name="gamePort"/>, tools to <paramref name="managementPort"/>. Sent again after every
    /// <see cref="IClusterWorker.Init"/>, because each game instance has its own ports.
    /// </summary>
    void Ready(i32 gamePort, i32 managementPort);
}

/// <summary>
/// Served by the cluster manager to <c>Cluster</c> peers: its clock, so every worker runs the same tick at the same
/// moment. A worker samples it several times before it reports ready, and again now and then against drift.
/// </summary>
[RpcSystem("cluster.clock", 1)]
public interface IClusterClock : IRpcSystem
{
    /// <summary>Answered at once with <see cref="IClusterClockListener.Sample"/> on the same connection.</summary>
    /// <param name="workerSentNs">The worker's clock when it asked; echoed back.</param>
    void RequestSample(i64 workerSentNs);
}

/// <summary>Implemented by workers; the answer to <see cref="IClusterClock.RequestSample"/>.</summary>
[RpcSystem("cluster.clock.listener", 1)]
public interface IClusterClockListener : IRpcSystem
{
    /// <param name="managerNs">The manager's clock when it answered.</param>
    /// <param name="tickZeroNs">When the manager's tick 0 is scheduled, on its clock.</param>
    void Sample(i64 workerSentNs, i64 managerNs, i64 tickZeroNs, i64 tickIntervalNs);
}

/// <summary>Served by the cluster manager to <c>Cluster</c> and <c>Management</c> peers: watch the cluster.</summary>
[RpcSystem("cluster.observation", 1)]
public interface IClusterObservation : IRpcSystem
{
    /// <summary>The peer gets the current maps on <see cref="IClusterMapListener"/> now and on every change.</summary>
    void Observe();
}

/// <summary>Implemented by workers; the cluster manager calls it after <see cref="IClusterRegistry.Register"/>.</summary>
[RpcSystem("cluster.worker", 4)]
public interface IClusterWorker : IRpcSystem
{
    /// <summary>The worker syncs its ticks with <see cref="IClusterClock"/>, starts its instance, then reports ready.</summary>
    /// <param name="worldSeed">Of every level of the cluster: what is generated anew for each cluster comes from it.</param>
    /// <param name="playerTransport">The scheme that players connect with; its transport listens on the game port.</param>
    void Init(ServerId serverId, SpacialGridInfo gridInfo, RegionAssignment assignment, string? level, u64 worldSeed,
        string playerTransport);

    /// <summary>Switches the worker's static world to <paramref name="level"/>, optionally clearing existing entities.</summary>
    void LoadLevel(string level, bool clearEntities);
}

/// <summary>Served by the cluster manager to <c>Management</c> peers: cluster-wide level control.</summary>
[RpcSystem("cluster.control", 1)]
public interface IClusterControl : IRpcSystem
{
    /// <summary>Tells all workers and connected clients to switch to <paramref name="level"/>.</summary>
    void SwitchLevel(string level, bool clearEntities);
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
