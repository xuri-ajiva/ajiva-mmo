using System.Diagnostics.Metrics;

namespace Engine.Server.ClusterManager;

/// <summary>The <c>Ajiva.Cluster</c> meter of the cluster manager: workers, observers and gateway joins.</summary>
public sealed class ClusterMetrics
{
    public const string MeterName = "Ajiva.Cluster";

    private readonly Counter<i64> _gatewayJoins;
    private i64 _registering;
    private i64 _ready;
    private i64 _observers;

    public ClusterMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        meter.CreateObservableGauge("cluster.workers", ObserveWorkers, "{worker}",
            "Connected workers: registered but not ready yet, or ready.");
        meter.CreateObservableGauge("cluster.observers", () => Volatile.Read(ref _observers), "{observer}",
            "Connections observing the cluster maps (editors, the app host).");
        _gatewayJoins = meter.CreateCounter<i64>("cluster.gateway.joins", "{join}", "Clients that joined through the gateway.");
    }

    public void SetPeers(i64 registering, i64 ready, i64 observers)
    {
        Volatile.Write(ref _registering, registering);
        Volatile.Write(ref _ready, ready);
        Volatile.Write(ref _observers, observers);
    }

    public void GatewayJoined() => _gatewayJoins.Add(1);

    private IEnumerable<Measurement<i64>> ObserveWorkers() =>
    [
        new(Volatile.Read(ref _registering), new KeyValuePair<string, object?>("state", "registered")),
        new(Volatile.Read(ref _ready), new KeyValuePair<string, object?>("state", "ready")),
    ];
}
