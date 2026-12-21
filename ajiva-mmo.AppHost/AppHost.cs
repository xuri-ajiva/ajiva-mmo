using System.Net.Sockets;
using Aspire.Hosting.ApplicationModel;
using Common.Networking.Link;
using Common.Networking.Rpc;
using Common.Networking.Transport.Quic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Server.Common.Rpc;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddDockerComposeEnvironment("compose");

// Servers and clients are built like the app host otherwise, and the Aspire CLI always builds that in Debug. Aspire
// reads the key when it starts the projects; given on the command line it gets overwritten.
var buildConfiguration = builder.Configuration["BuildConfiguration"] ?? "Debug";
builder.Configuration["AppHost:BuildConfiguration"] = buildConfiguration;

var cluster = builder.Configuration.GetSection("Cluster").Get<ClusterOptions>() ?? new ClusterOptions();
var clients = builder.Configuration.GetSection("Clients").Get<ClientOptions>() ?? new ClientOptions();
var assets = builder.Configuration.GetSection("Assets").Get<AssetOptions>() ?? new AssetOptions();

// One Link token key per run. Every process that gets it can mint its own access token, so only cluster processes
// and tools get it; game clients connect without a token (role Public).
var linkTokenKey = builder.AddParameter("link-token-key",
    new GenerateParameterDefault { MinLength = 48, Special = false }, secret: true);

// Link runs over QUIC (UDP). The endpoints are proxyless, so peers reach the cluster manager's listener directly on
// the configured ports, also from outside Aspire (a client started from the IDE).
var clusterManager = builder.AddDotnetProject("cluster-manager", "../ClusterManager/ClusterManager.csproj")
    .WithQuicEndpoint("management", cluster.ManagementPort)
    .WithQuicEndpoint("gateway", cluster.EntryPort)
    .WithEnvironment("ClusterConfiguration__ManagementPort", cluster.ManagementPort.ToString())
    .WithEnvironment("ClusterConfiguration__EntryPort", cluster.EntryPort.ToString())
    .WithEnvironment("ClusterConfiguration__Level", cluster.Level)
    .WithLinkTokenKey(linkTokenKey);
var management = clusterManager.GetEndpoint("management");
var gateway = clusterManager.GetEndpoint("gateway");

// Health comes from the cluster's own view: the app host observes the cluster manager over Link, like the editor.
// The cluster manager is healthy once it answers; a worker once the cluster manager lists it as ready. Nothing here
// waits on a worker, so there is no cycle: workers wait for the cluster manager, the cluster manager for nobody.
var observer = builder.AddResource(new ClusterObserverResource("cluster-observer"))
    .WithInitialState(new CustomResourceSnapshot
    {
        ResourceType = "ClusterObserver",
        Properties = [],
        State = new ResourceStateSnapshot("Not started", KnownResourceStateStyles.Info),
        IsHidden = true,
    })
    .WithParentRelationship(clusterManager)
    .WithCommand("reconnect", "Reconnect",
        context => context.Services.GetRequiredService<ClusterObserver>().ReconnectAsync(),
        new CommandOptions { Description = "Drop the observer's connection to the cluster manager and connect again" })
    .ExcludeFromManifest();
builder.Services.AddLink(link => link.AddQuic());
builder.Services.AddClusterObservationProxy();
builder.Services.AddAsRpcSystem<IClusterMapListener, ClusterObserver>();
builder.Services.AddSingleton(new ClusterObserverOptions($"quic://localhost:{cluster.ManagementPort}",
    linkTokenKey.Resource, observer.Resource));
builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
{
    @event.Services.GetRequiredService<ClusterObserver>().Start();
    return Task.CompletedTask;
});
var health = builder.Services.AddHealthChecks()
    .AddTypeActivatedCheck<ClusterManagerHealthCheck>("cluster-manager-link");
clusterManager.WithHealthCheck("cluster-manager-link");

// The asset server is a role of the Server exe. It holds its store's lock while it runs, so cooks publish through it.
// Local processes also read content-addressed blobs directly from this folder in read-only mode to skip loopback copies.
var assetStorePath = Path.GetFullPath(assets.Store ?? "../../ajiva-assets", builder.AppHostDirectory);
var assetServer = builder.AddDotnetProject("assets", "../Server/Server.csproj")
    .WithQuicEndpoint("assets", assets.Port)
    .WithArgs("--ServerConfiguration:Roles", "Assets", "--AssetServer:Port", assets.Port.ToString(),
        "--AssetServer:Store", assetStorePath)
    .WithLinkTokenKey(linkTokenKey)
    .WithCookCommand(linkTokenKey, $"quic://localhost:{assets.Port}", buildConfiguration);
var assetEndpoint = assetServer.GetEndpoint("assets");

// Workers listen on free ports and report them to the cluster manager, so they need no endpoints here. The first
// `Workers` start with the app host; the rest wait to be started from the dashboard. They load prefabs from the asset
// server into an in-memory cache: several processes sharing one cache folder would race on its closure pointers.
for (var i = 1; i <= Math.Max(cluster.Workers, cluster.MaxWorkers); i++)
{
    var name = $"worker-{i}";
    health.AddTypeActivatedCheck<WorkerHealthCheck>($"{name}-ready", name);
    var worker = builder.AddDotnetProject(name, "../Server/Server.csproj")
        .WithArgs("--ServerConfiguration:ClusterManagerAddress", management, "--ServerConfiguration:Name", name,
            "--Assets:Address", assetEndpoint, "--Assets:ReadOnlyBlobFolder", assetStorePath,
            "--ServerConfiguration:Level", cluster.Level)
        .WithLinkTokenKey(linkTokenKey)
        .WithHealthCheck($"{name}-ready")
        .WithParentRelationship(clusterManager)
        .WaitFor(clusterManager);
    if (i > cluster.Workers)
        worker.WithExplicitStart();
}

// Clients boot their window/GPU in parallel with the cluster and retry their initial Link connections on a short backoff.
// Launch profiles still apply (working directory, environment), and Aspire appends these arguments after the profile's own.
for (var i = 1; i <= clients.Desktop; i++)
{
    builder.AddDotnetProject($"desktop-{i}", "../Client.Desktop/Client.Desktop.csproj")
        .WithArgs("--ClientConfiguration:AutoConnect=true", "--ClientConfiguration:AutoConnectAddress", gateway,
            "--Assets:Address", assetEndpoint, "--Assets:ReadOnlyBlobFolder", assetStorePath)
        .WithExplicitStart();
}

for (var i = 1; i <= clients.Editor; i++)
{
    var editor = builder.AddDotnetProject($"editor-{i}", "../Client.Editor/Client.Editor.csproj")
        .WithArgs("--ClientConfiguration:AutoConnect=true", "--ClientConfiguration:AutoConnectAddress", gateway,
            "--ClientConfiguration:ClusterManagerAddress", management, "--Assets:Address", assetEndpoint,
            "--Assets:ReadOnlyBlobFolder", assetStorePath)
        .WithLinkTokenKey(linkTokenKey);
    if (!clients.AutoStartEditor || i > 1)
        editor.WithExplicitStart();
}

builder.AddNativeLibraries();

var webProxy = builder.AddDotnetProject("web-proxy", "../WebProxy/WebProxy.csproj")
    .WithHttpEndpoint(port: 5280, name: "http", isProxied: false)
    .WithArgs("--WebProxy:GatewayAddress", gateway, "--WebProxy:AssetServerAddress", assetEndpoint,
        "--WebProxy:ClusterManagerAddress", management)
    .WithLinkTokenKey(linkTokenKey)
    .WaitFor(clusterManager)
    .WaitFor(assetServer);

var repoRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, ".."));
builder.AddExecutable("browser-1", "dotnet", repoRoot,
        "run", "--project", "Client.Browser/Client.Browser.csproj", "--launch-profile", "Client.Browser")
    .WithHttpEndpoint(port: 5180, name: "http", isProxied: false)
    .WithHttpsEndpoint(port: 7180, name: "https", isProxied: false)
    .WaitFor(webProxy)
    .WithExplicitStart();

builder.Build().Run();

/// <summary>The <c>Cluster</c> section of the app host's settings.</summary>
internal sealed record ClusterOptions
{
    /// <summary>The cluster manager's port for workers and tools.</summary>
    public int ManagementPort { get; init; } = 8888;

    /// <summary>The cluster manager's gateway port for game clients.</summary>
    public int EntryPort { get; init; } = 7777;

    /// <summary>The level clients load and workers collide with.</summary>
    public string Level { get; init; } = "Sponza";

    /// <summary>Workers started with the app host.</summary>
    public int Workers { get; init; } = 4;

    /// <summary>Worker slots in the dashboard; those above <see cref="Workers"/> are started by hand.</summary>
    public int MaxWorkers { get; init; } = 8;
}

/// <summary>The <c>Clients</c> section: how many of each client the dashboard offers to start.</summary>
internal sealed record ClientOptions
{
    public int Desktop { get; init; } = 1;
    public int Editor { get; init; } = 1;

    /// <summary>Start <c>editor-1</c> with the app host instead of waiting for a manual start from the dashboard.</summary>
    public bool AutoStartEditor { get; init; } = true;
}

/// <summary>The <c>Assets</c> section: where the asset server listens and which store it serves.</summary>
internal sealed record AssetOptions
{
    public int Port { get; init; } = 7779;

    /// <summary>The blob store folder, relative to the app host project. Defaults to a sibling of the repository.</summary>
    public string? Store { get; init; }
}

internal static class AppHostExtensions
{
    /// <summary>A proxyless QUIC endpoint: the process listens on <paramref name="port"/> itself.</summary>
    public static IResourceBuilder<T> WithQuicEndpoint<T>(this IResourceBuilder<T> builder, string name, int port)
        where T : IResourceWithEndpoints =>
        builder.WithEndpoint(port: port, targetPort: port, scheme: "quic", name: name, isProxied: false,
            protocol: ProtocolType.Udp);

    /// <summary>Lets the process mint and validate Link access tokens (read as <c>Link:TokenKey</c>).</summary>
    public static IResourceBuilder<T> WithLinkTokenKey<T>(this IResourceBuilder<T> builder,
        IResourceBuilder<ParameterResource> key) where T : IResourceWithEnvironment =>
        builder.WithEnvironment("Link__TokenKey", key);
}
