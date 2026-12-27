using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;
using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Server.Core.Rpc;
using Engine.Server.Core.SpacialPartitioning;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Engine.Hosting.Core;

/// <summary>
/// The observer as a dashboard resource: hidden by default (View options, Show hidden resources), like a system
/// component. Its state is the observer's, its properties are the server map, its console log the state changes.
/// </summary>
internal sealed class ClusterObserverResource(string name) : Resource(name);

/// <summary>Where the app host reaches the cluster manager, the Link token key, and the resource to report on.</summary>
internal sealed record ClusterObserverOptions(string ManagementAddress, ParameterResource TokenKey,
    ClusterObserverResource Resource);

/// <summary>
/// The app host's view of the cluster, for health checks: one Link connection to the cluster manager with a
/// <c>Management</c> token, observing the cluster maps the way the editor does. Reconnects when the connection drops.
/// </summary>
/// <remarks>
/// Started from <c>BeforeStartEvent</c>, because the app host doesn't run <c>IHostedService</c>s registered in its
/// services. Stopped when the app host's service provider disposes it.
/// </remarks>
internal sealed class ClusterObserver(
    LinkEndpointFactory factory,
    ClusterObserverOptions options,
    ResourceNotificationService notifications,
    ResourceLoggerService resourceLogs,
    ILogger<ClusterObserver> logger) : IClusterMapListener, IAsyncDisposable
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(1);

    private sealed record ObserverState(string Text, string Style, string Detail);

    private readonly CancellationTokenSource _stopping = new();
    private readonly ILogger _resourceLog = resourceLogs.GetLogger(options.Resource);
    private Task? _observing;
    private volatile LinkClient? _client;
    private volatile ServerInfo[]? _servers;
    private volatile ObserverState _state = new("Not started", KnownResourceStateStyles.Info, "Observer not started");

    /// <summary>The latest server map, or <c>null</c> while the cluster manager isn't reachable or hasn't sent one yet.</summary>
    public ServerInfo[]? Servers => _client is { IsConnected: true } ? _servers : null;

    /// <summary>Why <see cref="Servers"/> is <c>null</c>, for the health check's description.</summary>
    public string Status => _state.Detail;

    /// <summary>Starts observing in the background. Call once.</summary>
    public void Start()
    {
        if (_observing is not null) throw new InvalidOperationException("The cluster observer is already running.");
        _observing = Task.Run(async () =>
        {
            try
            {
                await ObserveAsync(_stopping.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                logger.LogError(e, "Cluster health observer failed; cluster health stays unknown");
                SetState("Failed", KnownResourceStateStyles.Error, $"Observer failed: {e.GetBaseException().Message}");
            }
        });
    }

    /// <summary>Drops the connection; the observer connects again right after. For the dashboard's Reconnect command.</summary>
    public async Task<ExecuteCommandResult> ReconnectAsync()
    {
        if (_client is not { IsConnected: true } client)
            return CommandResults.Failure("Not connected; the observer is already retrying.");
        await client.DisconnectAsync();
        return CommandResults.Success();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        if (_observing is not null)
            await _observing;
        _stopping.Dispose();
    }

    private async Task ObserveAsync(CancellationToken stoppingToken)
    {
        SetState("Starting", KnownResourceStateStyles.Info, "Waiting for the Link token key");
        var key = await options.TokenKey.GetValueAsync(stoppingToken)
                  ?? throw new InvalidOperationException("The Link token key parameter has no value.");
        var signer = LinkTokenSigner.FromSecret(key);
        using var instrumentation = new Instrumentation("Engine.Hosting.DevAppHost", "1.0");

        // Created here, not in the constructor: creating a client resolves the RPC registry, which resolves this class.
        await using var client = factory.CreateClient();
        _client = client;
        client.HandlePacketsAsync();

        var retrying = false;
        var retryDelay = InitialRetryDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<LinkPeer, LinkDisconnectInfo> onDisconnected = (_, _) => disconnected.TrySetResult();
            client.Disconnected += onDisconnected;
            try
            {
                // While retrying, the failure stays the state; flipping to "Connecting" each time would log every retry.
                if (!retrying)
                    SetState("Connecting", KnownResourceStateStyles.Info, $"Connecting to {options.ManagementAddress}");
                client.AccessToken = signer.Issue(new LinkTokenClaims(LinkRole.Management, []), TokenLifetime);
                await client.ConnectAsync(instrumentation, options.ManagementAddress, stoppingToken);
                retrying = false;
                retryDelay = InitialRetryDelay;
                SetState("Connecting", KnownResourceStateStyles.Info, "Connected, waiting for the server map");
                client.GetProxy<IClusterObservation>().Observe();
                await disconnected.Task.WaitAsync(stoppingToken);
                SetState("Unreachable", KnownResourceStateStyles.Error,
                    $"Lost the cluster manager: {client.LastDisconnect}");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                retrying = true;
                SetState("Unreachable", KnownResourceStateStyles.Warn,
                    $"Can't reach {options.ManagementAddress}: {e.GetBaseException().Message}");
            }
            finally
            {
                client.Disconnected -= onDisconnected;
                _servers = null;
                Publish();
            }

            await Task.Delay(retryDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            retryDelay = TimeSpan.FromMilliseconds(Math.Min(retryDelay.TotalMilliseconds * 2, MaxRetryDelay.TotalMilliseconds));
        }
    }

    /// <summary>Logs only changes, so a cluster manager that stays down doesn't log every retry.</summary>
    private void SetState(string text, string style, string detail)
    {
        if (detail == _state.Detail) return;
        _state = new ObserverState(text, style, detail);
        _resourceLog.LogInformation("{Status}", detail);
        Publish();
    }

    public void ClusterMapUpdate(RegionAssignment[] assignments)
    {
    }

    public void ServerMapUpdate(ServerInfo[] servers)
    {
        _servers = servers;
        SetState("Observing", KnownResourceStateStyles.Success, "Observing the cluster");
        Publish();
    }

    /// <summary>
    /// Pushes the current state and server map to the dashboard. The update reads the fields when it is applied, so
    /// updates that overtake each other still end with the latest values.
    /// </summary>
    private void Publish()
    {
        var update = notifications.PublishUpdateAsync(options.Resource, snapshot => snapshot with
        {
            State = new ResourceStateSnapshot(_state.Text, _state.Style),
            Properties = Properties(snapshot.Properties),
        });
        if (!update.IsCompletedSuccessfully)
            _ = update.ContinueWith(t => logger.LogWarning(t.Exception, "Could not update the cluster observer resource"),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    private ImmutableArray<ResourcePropertySnapshot> Properties(ImmutableArray<ResourcePropertySnapshot> current)
    {
        var properties = current.Where(p => !p.Name.StartsWith("cluster.", StringComparison.Ordinal)).ToList();
        properties.Add(new ResourcePropertySnapshot("cluster.status", _state.Detail) { DisplayName = "Status" });
        properties.Add(new ResourcePropertySnapshot("cluster.address", options.ManagementAddress)
            { DisplayName = "Cluster manager" });
        if (Servers is { } servers)
        {
            properties.Add(new ResourcePropertySnapshot("cluster.ready", $"{servers.Count(s => s.IsReady)} of {servers.Length}")
                { DisplayName = "Workers ready" });
            foreach (var server in servers.OrderBy(s => s.Name, StringComparer.Ordinal))
            {
                var state = server.IsReady
                    ? $"{server.ServerId} ready, game port {server.GamePort}, management port {server.ManagementPort}"
                    : $"{server.ServerId} registered, not ready";
                properties.Add(new ResourcePropertySnapshot($"cluster.server.{server.ServerId.Value}", state)
                    { DisplayName = server.Name });
            }
        }

        return [.. properties];
    }
}

/// <summary>
/// The cluster manager is healthy once it answers a Link handshake and sends its server map. Live worker counts are
/// on the <c>cluster-observer</c> resource: Aspire re-runs a passing check only now and then, so they would go stale here.
/// </summary>
internal sealed class ClusterManagerHealthCheck(ClusterObserver observer) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(observer.Servers is not null
            ? HealthCheckResult.Healthy("Answers over Link and sends the cluster maps")
            : HealthCheckResult.Unhealthy(observer.Status));
}

/// <summary>A worker is healthy once the cluster manager lists it, under its resource name, as ready.</summary>
internal sealed class WorkerHealthCheck(ClusterObserver observer, string workerName) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (observer.Servers is not { } servers)
            return Task.FromResult(HealthCheckResult.Unhealthy("Cluster manager unreachable, so the worker's state is unknown"));

        // A restarted worker can briefly be listed twice under its name; the ready entry wins.
        var entries = servers.Where(s => s.Name == workerName).ToArray();
        foreach (var entry in entries)
        {
            if (entry.IsReady)
                return Task.FromResult(HealthCheckResult.Healthy(
                    $"{entry.ServerId}: game port {entry.GamePort}, management port {entry.ManagementPort}"));
        }

        return Task.FromResult(entries.Length > 0
            ? HealthCheckResult.Unhealthy($"Registered as {entries[0].ServerId}, not ready yet, or waiting because every region has a worker")
            : HealthCheckResult.Unhealthy("Not registered with the cluster manager"));
    }
}
