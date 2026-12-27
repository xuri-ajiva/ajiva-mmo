using System.Net.Sockets;
using Aspire.Hosting.ApplicationModel;
using Engine.Common.Core.Games;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Networking.Transport.Quic;
using Engine.Server.Core.Rpc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Engine.Hosting.Core;

/// <summary>A game to run in the cluster: its code, and the assets of its own.</summary>
/// <param name="ServerModule">The assembly every worker loads (<see cref="GameModules"/>).</param>
/// <param name="ClientModule">The assembly every client loads.</param>
/// <param name="Content">
/// The project folder with its levels and prefabs: cooked into the asset store before the cluster starts, and opened by editors.
/// </param>
public sealed record GameDeployment(string ServerModule, string ClientModule, string Content);

public static class AjivaCluster
{
    /// <summary>
    /// Adds a cluster: cluster manager, asset server, workers and clients, set up by the app host's <c>Cluster</c>,
    /// <c>Assets</c> and <c>Clients</c> sections.
    /// </summary>
    /// <param name="game">Null for the engine alone. Its paths are relative to the app host's folder.</param>
    public static void AddAjivaCluster(this IDistributedApplicationBuilder builder, GameDeployment? game = null)
    {
        var repoRoot = RepositoryAbove(builder.AppHostDirectory);
        game = game is null ? null : new GameDeployment(Path.GetFullPath(game.ServerModule, builder.AppHostDirectory),
            Path.GetFullPath(game.ClientModule, builder.AppHostDirectory), Path.GetFullPath(game.Content, builder.AppHostDirectory));

        builder.AddDockerComposeEnvironment("compose");

        // Servers and clients are built like the app host otherwise, and the Aspire CLI always builds that in Debug. Aspire
        // reads the key when it starts the projects; given on the command line it gets overwritten.
        var buildConfiguration = builder.Configuration["BuildConfiguration"] ?? "Debug";
        builder.Configuration["AppHost:BuildConfiguration"] = buildConfiguration;

        var cluster = builder.Configuration.GetSection("Cluster").Get<ClusterOptions>() ?? new ClusterOptions();
        var clients = builder.Configuration.GetSection("Clients").Get<ClientOptions>() ?? new ClientOptions();
        var assets = builder.Configuration.GetSection("Assets").Get<AssetOptions>() ?? new AssetOptions();

        // Every process that gets the Link token key can mint its own access token, so only cluster processes and tools
        // get it; game clients connect without a token (role Public). A deployment gets a key of its own.
        if (builder.ExecutionContext.IsRunMode)
            builder.Configuration["Parameters:link-token-key"] ??= LocalClusterKey.GetOrCreate();
        var linkTokenKey = builder.AddParameter("link-token-key",
            new GenerateParameterDefault { MinLength = 48, Special = false }, secret: true);

        // Link runs over QUIC (UDP). The endpoints are proxyless, so peers reach the cluster manager's listener directly on
        // the configured ports, also from outside Aspire (a client started from the IDE).
        var clusterManager = builder.AddDotnetProject("cluster-manager", InRepository("Engine/Server/ClusterManager/ClusterManager.csproj"))
            .WithQuicEndpoint("management", cluster.ManagementPort)
            .WithQuicEndpoint("gateway", cluster.EntryPort)
            .WithEnvironment("ClusterConfiguration__ManagementPort", cluster.ManagementPort.ToString())
            .WithEnvironment("ClusterConfiguration__EntryPort", cluster.EntryPort.ToString())
            .WithEnvironment("ClusterConfiguration__Level", cluster.Level)
            .WithWorld(cluster)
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
        var assetStorePath = assets.Store is { } store
            ? Path.GetFullPath(store, builder.AppHostDirectory)
            : InRepository("../ajiva-assets");
        var assetServer = builder.AddDotnetProject("assets", InRepository("Engine/Server/GameServer/GameServer.csproj"))
            .WithQuicEndpoint("assets", assets.Port)
            .WithArgs("--ServerConfiguration:Roles", "Assets", "--AssetServer:Port", assets.Port.ToString(),
                "--AssetServer:Store", assetStorePath)
            .WithLinkTokenKey(linkTokenKey)
            .WithCookCommand(repoRoot, linkTokenKey, $"quic://localhost:{assets.Port}", buildConfiguration, game);
        var assetEndpoint = assetServer.GetEndpoint("assets");

        if (game is not null)
            assetServer.WaitForCompletion(builder.AddGameContent(game, repoRoot, assetStorePath, buildConfiguration));

        // Workers listen on free ports and report them to the cluster manager, so they need no endpoints here. The first
        // `Workers` start with the app host; the rest wait to be started from the dashboard. They load prefabs from the asset
        // server into an in-memory cache: several processes sharing one cache folder would race on its closure pointers.
        for (var i = 1; i <= Math.Max(cluster.Workers, cluster.MaxWorkers); i++)
        {
            var name = $"worker-{i}";
            health.AddTypeActivatedCheck<WorkerHealthCheck>($"{name}-ready", name);
            var worker = builder.AddDotnetProject(name, InRepository("Engine/Server/GameServer/GameServer.csproj"))
                .WithArgs("--ServerConfiguration:ClusterManagerAddress", management, "--ServerConfiguration:Name", name,
                    "--Assets:Address", assetEndpoint, "--Assets:ReadOnlyBlobFolder", assetStorePath,
                    "--ServerConfiguration:Level", cluster.Level)
                .WithGameModule(game?.ServerModule)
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
            var desktop = builder.AddDotnetProject($"desktop-{i}", InRepository("Engine/Client/Desktop/Desktop.csproj"))
                .WithArgs("--ClientConfiguration:AutoConnect=true", "--ClientConfiguration:AutoConnectAddress", gateway,
                    "--Assets:Address", assetEndpoint, "--Assets:ReadOnlyBlobFolder", assetStorePath)
                .WithGameModule(game?.ClientModule);
            if (i > clients.AutoStartDesktop)
                desktop.WithExplicitStart();
        }

        for (var i = 1; i <= clients.Editor; i++)
        {
            var editor = builder.AddDotnetProject($"editor-{i}", InRepository("Engine/Editor/Editor.csproj"))
                .WithArgs("--ClientConfiguration:AutoConnect=true", "--ClientConfiguration:AutoConnectAddress", gateway,
                    "--ClientConfiguration:ClusterManagerAddress", management, "--Assets:Address", assetEndpoint,
                    "--Assets:ReadOnlyBlobFolder", assetStorePath)
                .WithGameModule(game?.ClientModule)
                .WithLinkTokenKey(linkTokenKey);
            if (game is not null)
                editor.WithArgs("--Editor:Project", game.Content);
            if (!clients.AutoStartEditor || i > 1)
                editor.WithExplicitStart();
        }

        builder.AddNativeLibraries(repoRoot);

        if (!clients.Browser) return;

        var webProxy = builder.AddDotnetProject("web-proxy", InRepository("Engine/Server/WebProxy/WebProxy.csproj"))
            .WithHttpEndpoint(port: 5280, name: "http", isProxied: false)
            .WithArgs("--WebProxy:GatewayAddress", gateway, "--WebProxy:AssetServerAddress", assetEndpoint,
                "--WebProxy:ClusterManagerAddress", management)
            .WithLinkTokenKey(linkTokenKey)
            .WaitFor(clusterManager)
            .WaitFor(assetServer);

        builder.AddExecutable("browser-1", "dotnet", repoRoot,
                "run", "--project", "Engine/Client/Browser/Browser.csproj", "--launch-profile", "Engine.Client.Browser")
            .WithHttpEndpoint(port: 5180, name: "http", isProxied: false)
            .WithHttpsEndpoint(port: 7180, name: "https", isProxied: false)
            .WaitFor(webProxy)
            .WithExplicitStart();

        string InRepository(string path) => Path.GetFullPath(path, repoRoot);
    }

    private static string RepositoryAbove(string folder)
    {
        for (var current = folder; current is not null; current = Path.GetDirectoryName(current))
            if (File.Exists(Path.Combine(current, "ajiva-mmo.slnx"))) return current;
        throw new DirectoryNotFoundException($"{folder} is not inside the ajiva-mmo repository.");
    }
}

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

    /// <summary>Ticks per second; the cluster manager's own setting without it.</summary>
    public double? TickRate { get; init; }

    /// <summary>
    /// How players connect to the workers: <c>quic</c>, <c>tcp+tls</c> or <c>tcp</c>; the cluster manager's own setting
    /// without it. The browser client needs <c>quic</c>.
    /// </summary>
    public string? PlayerTransport { get; init; }

    /// <summary>
    /// The side of a chunk in whole metres; the cluster manager's own setting without it. Players are sent whole chunks, so
    /// a crowded world with a short view wants small ones, and a wide, sparse one large ones.
    /// </summary>
    public int? ChunkSize { get; init; }

    /// <summary>The side of the world in metres, around the origin; 200 chunks without it.</summary>
    public int? WorldSize { get; init; }

    /// <summary>Into how many regions the world is split along x and z, each for one worker. Those without one are holes.</summary>
    public int RegionColumns { get; init; } = 2;

    /// <inheritdoc cref="RegionColumns"/>
    public int RegionRows { get; init; } = 2;
}

/// <summary>The <c>Clients</c> section: how many of each client the dashboard offers to start.</summary>
internal sealed record ClientOptions
{
    public int Desktop { get; init; } = 1;
    public int Editor { get; init; } = 1;

    /// <summary>How many of the desktop clients start with the app host instead of from the dashboard.</summary>
    public int AutoStartDesktop { get; init; }

    /// <summary>Whether there is a browser client, and the web proxy it needs.</summary>
    public bool Browser { get; init; } = true;

    /// <summary>Start <c>editor-1</c> with the app host instead of waiting for a manual start from the dashboard.</summary>
    public bool AutoStartEditor { get; init; } = true;
}

/// <summary>The <c>Assets</c> section: where the asset server listens and which store it serves.</summary>
internal sealed record AssetOptions
{
    public int Port { get; init; } = 7779;

    /// <summary>The blob store folder, relative to the app host project. Defaults to <c>ajiva-assets</c> next to the repository.</summary>
    public string? Store { get; init; }
}

internal static class AppHostExtensions
{
    /// <summary>A proxyless QUIC endpoint: the process listens on <paramref name="port"/> itself.</summary>
    public static IResourceBuilder<T> WithQuicEndpoint<T>(this IResourceBuilder<T> builder, string name, int port)
        where T : IResourceWithEndpoints =>
        builder.WithEndpoint(port: port, targetPort: port, scheme: "quic", name: name, isProxied: false,
            protocol: ProtocolType.Udp);

    public static IResourceBuilder<T> WithWorld<T>(this IResourceBuilder<T> builder, ClusterOptions cluster)
        where T : IResourceWithEnvironment
    {
        builder.WithEnvironment("ClusterConfiguration__RegionColumns", cluster.RegionColumns.ToString())
            .WithEnvironment("ClusterConfiguration__RegionRows", cluster.RegionRows.ToString());
        if (cluster.WorldSize is { } worldSize)
            builder.WithEnvironment("ClusterConfiguration__WorldSize", worldSize.ToString());
        if (cluster.TickRate is { } rate)
            builder.WithEnvironment("ClusterConfiguration__TickInterval", TimeSpan.FromSeconds(1 / rate).ToString("c"));
        if (cluster.PlayerTransport is { } transport)
            builder.WithEnvironment("ClusterConfiguration__PlayerTransport", transport);
        if (cluster.ChunkSize is not { } size) return builder;
        foreach (var axis in (string[])["X", "Y", "Z"])
            builder.WithEnvironment($"ClusterConfiguration__GridSize__{axis}", size.ToString());
        return builder;
    }

    /// <summary>The engine's program loads the game's <paramref name="module"/>, if there is one.</summary>
    public static IResourceBuilder<T> WithGameModule<T>(this IResourceBuilder<T> builder, string? module)
        where T : IResourceWithArgs =>
        module is null ? builder : builder.WithArgs($"--{GameModules.ConfigurationKey}", module);

    /// <summary>
    /// Cooks the engine's shaders and the game's content into the store folder, which no asset server may have open
    /// yet. Runs the editor as last built.
    /// </summary>
    public static IResourceBuilder<ExecutableResource> AddGameContent(this IDistributedApplicationBuilder builder,
        GameDeployment game, string repoRoot, string store, string buildConfiguration)
    {
        string[] cook = ["run", "--project", "Engine/Editor/Editor.csproj", "-c", buildConfiguration, "--no-build", "--no-launch-profile", "--", "cook"];
        var shaders = builder.AddExecutable("cook-shaders", "dotnet", repoRoot, [.. cook, "--shaders", "--store", store])
            .ExcludeFromManifest();
        return builder.AddExecutable("cook-content", "dotnet", repoRoot, [.. cook, game.Content, "--store", store, "--game", game.ClientModule])
            .WaitForCompletion(shaders)
            .ExcludeFromManifest();
    }

    /// <summary>Lets the process mint and validate Link access tokens (read as <c>Link:TokenKey</c>).</summary>
    public static IResourceBuilder<T> WithLinkTokenKey<T>(this IResourceBuilder<T> builder,
        IResourceBuilder<ParameterResource> key) where T : IResourceWithEnvironment =>
        builder.WithEnvironment("Link__TokenKey", key);
}
