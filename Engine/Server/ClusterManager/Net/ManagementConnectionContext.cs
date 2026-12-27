using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Rpc;

namespace Engine.Server.ClusterManager.Net;

/// <summary>
/// One peer on the management port, and that connection's implementation of the cluster systems (one object per
/// connection). The calls go to <see cref="ClusterServer"/> with this peer; its state is only touched under the
/// cluster server's state lock.
/// </summary>
public sealed class ManagementConnectionContext(LinkServerConnection connection, ClusterServer cluster)
    : IClusterRegistry, IClusterObservation, IClusterControl, IClusterClock
{
    public LinkServerConnection Connection { get; } = connection;
    public ServerId? ServerId { get; set; }
    public string? ServerName { get; set; }

    /// <summary>False for a worker that waits for one, because others have all of them.</summary>
    public bool HasRegion { get; set; }

    public bool IsReady { get; set; }
    public bool IsObserver { get; set; }
    public i32 ManagementPort { get; set; }
    public i32 GamePort { get; set; }

    public void Register(string name) => cluster.Register(this, name);
    public void Ready(i32 gamePort, i32 managementPort) => cluster.Ready(this, gamePort, managementPort);
    public void Observe() => cluster.Observe(this);
    public void SwitchLevel(string level, bool clearEntities) => cluster.SwitchLevel(level, clearEntities);
    public void RequestSample(i64 workerSentNs) => cluster.AnswerClockSample(this, workerSentNs);
}
