using System.Net;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Server.Core.Rpc;
using Engine.Server.Core.SpacialPartitioning;

namespace Engine.Server.WebProxy;

/// <summary>
/// Resolves WebSocket route targets to upstream Link URIs. Optionally observes the cluster manager via
/// <see cref="IClusterObservation"/> to track ready workers by <see cref="ServerId"/> and validate direct targets.
/// </summary>
/// <remarks>
/// Forward reference for a future smart fan-out proxy: this directory already receives <see cref="ServerMapUpdate"/>
/// and <see cref="ClusterMapUpdate"/> (region assignments), which a smart edge node can use to subscribe once to each
/// worker's chunks and route client <see cref="Engine.Common.Core.Rpc.IPlayerInput"/> to the worker owning the player's region.
/// </remarks>
public sealed class ClusterTargetDirectory(
    WebProxyOptions options,
    LinkEndpointFactory factory,
    Instrumentation instrumentation,
    ILogger<ClusterTargetDirectory> logger,
    ILinkTokenIssuer? tokenIssuer = null) : BackgroundService, IClusterMapListener
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(2);

    private volatile ServerInfo[] _servers = [];
    private volatile RegionAssignment[] _regions = [];
    private volatile bool _observing;

    public bool IsObserving => _observing;
    public ServerInfo[] Servers => _servers;
    public RegionAssignment[] Regions => _regions;

    public Uri ResolveGateway() => LinkAddress.Parse(options.GatewayAddress);

    public Uri ResolveAssetServer() => LinkAddress.Parse(options.AssetServerAddress);

    /// <summary>Resolves <c>/ws/server/{serverId}</c> from the observed server map.</summary>
    public bool TryResolveServerId(u16 rawServerId, out Uri address)
    {
        var id = new ServerId(rawServerId);
        foreach (var server in _servers)
        {
            if (server.ServerId == id && server.IsReady)
            {
                address = ToQuicUri(server.Address, server.GamePort);
                return true;
            }
        }

        address = null!;
        return false;
    }

    /// <summary>
    /// Resolves <c>/ws/game?target=host:port</c>. Matches ready workers from the observed server map first; falls back
    /// to loopback targets when <see cref="WebProxyOptions.AllowLoopbackTargets"/> is enabled.
    /// </summary>
    public bool TryResolveGameTarget(string target, out Uri address, out string? error)
    {
        address = null!;
        error = null;
        if (string.IsNullOrWhiteSpace(target))
        {
            error = "Missing 'target' query parameter.";
            return false;
        }

        Uri parsed;
        try
        {
            parsed = LinkAddress.Parse(target);
        }
        catch (FormatException e)
        {
            error = e.Message;
            return false;
        }

        if (parsed.Port <= 0)
        {
            error = "Target must specify a valid port.";
            return false;
        }

        // Prefer matching a known ready worker's GamePort (never ManagementPort).
        foreach (var server in _servers)
        {
            if (!server.IsReady || server.GamePort != parsed.Port) continue;
            if (HostMatches(parsed.IdnHost, server.Address))
            {
                address = ToQuicUri(server.Address, server.GamePort);
                return true;
            }
        }

        if (options.AllowLoopbackTargets && IsLoopbackHost(parsed.IdnHost))
        {
            address = parsed;
            return true;
        }

        error = _observing
            ? $"Target '{target}' is not a ready game server in the cluster map."
            : $"Target '{target}' is rejected (cluster observation is disabled and non-loopback targets are disallowed).";
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(options.ClusterManagerAddress) || tokenIssuer is null)
        {
            logger.LogInformation(
                "Cluster observation disabled (ClusterManagerAddress or Link:TokenKey not set); serving /ws/gateway -> {Gateway} and loopback /ws/game targets",
                options.GatewayAddress);
            return;
        }

        await using var client = factory.CreateClient();
        client.HandlePacketsAsync();

        var retryDelay = InitialRetryDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<LinkPeer, LinkDisconnectInfo> onDisconnected = (_, _) => disconnected.TrySetResult();
            client.Disconnected += onDisconnected;
            try
            {
                client.AccessToken = tokenIssuer.Issue(new LinkTokenClaims(LinkRole.Management, []), TokenLifetime);
                await client.ConnectAsync(instrumentation, options.ClusterManagerAddress, stoppingToken);
                retryDelay = InitialRetryDelay;
                client.GetProxy<IClusterObservation>().Observe();
                _observing = true;
                logger.LogInformation("Observing cluster manager at {Address}", options.ClusterManagerAddress);
                await disconnected.Task.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Cluster manager observation failed for {Address}; retrying", options.ClusterManagerAddress);
            }
            finally
            {
                client.Disconnected -= onDisconnected;
                _observing = false;
                _servers = [];
                _regions = [];
            }

            await Task.Delay(retryDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }

    public void ClusterMapUpdate(RegionAssignment[] assignments) => _regions = assignments;

    public void ServerMapUpdate(ServerInfo[] servers)
    {
        _servers = servers;
        logger.LogInformation("Server map updated: {Ready}/{Total} workers ready",
            servers.Count(s => s.IsReady), servers.Length);
    }

    private static Uri ToQuicUri(string host, i32 port)
    {
        var formattedHost = IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{ip}]"
            : host;
        return new Uri($"quic://{formattedHost}:{port}");
    }

    private static bool IsLoopbackHost(string host)
        => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
           || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    private static bool HostMatches(string requested, string serverHost)
    {
        if (string.Equals(requested, serverHost, StringComparison.OrdinalIgnoreCase))
            return true;
        if (IsLoopbackHost(requested) && IsLoopbackHost(serverHost))
            return true;
        return IPAddress.TryParse(requested, out var a) && IPAddress.TryParse(serverHost, out var b) && a.Equals(b);
    }
}
