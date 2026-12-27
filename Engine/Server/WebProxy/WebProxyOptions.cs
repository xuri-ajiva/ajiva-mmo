namespace Engine.Server.WebProxy;

/// <summary>Configuration for <c>WebProxy</c> (bound from the <c>WebProxy</c> section).</summary>
public sealed class WebProxyOptions
{
    /// <summary>Upstream ClusterManager gateway address (EntryPort), e.g. <c>quic://localhost:7777</c>.</summary>
    public string GatewayAddress { get; set; } = "quic://localhost:7777";

    /// <summary>Upstream AssetServer address, e.g. <c>quic://localhost:7779</c>.</summary>
    public string AssetServerAddress { get; set; } = "quic://localhost:7779";

    /// <summary>
    /// Optional ClusterManager management address, e.g. <c>quic://localhost:8888</c>. When set together with
    /// <c>Link:TokenKey</c>, the proxy observes <see cref="Engine.Server.Core.Rpc.IClusterObservation"/> so it can route
    /// <c>/ws/server/{serverId}</c> and validate <c>/ws/game?target=...</c> against the live server map.
    /// </summary>
    public string? ClusterManagerAddress { get; set; }

    /// <summary>
    /// Allows <c>/ws/game?target=host:port</c> to bridge to loopback addresses even when the proxy is not observing
    /// the cluster manager (for example when running standalone against an already-running local AppHost).
    /// </summary>
    public bool AllowLoopbackTargets { get; set; } = true;
}
