using Engine.Common.Core;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Microsoft.Extensions.DependencyInjection;
using Engine.Server.Core.Config;

namespace Engine.Server.Core.Assets;

/// <summary>Configuration section <c>AssetServer</c>.</summary>
public sealed class AssetServerConfiguration
{
    public const string Section = "AssetServer";

    public i32 Port { get; set; } = 7779;

    /// <summary>The blob store folder; its catalog revisions live in the same folder.</summary>
    public string? Store { get; set; }
}

/// <summary>
/// Serves an <see cref="AssetServer"/> over Link. Everyone may read the catalog and download blobs; publishing is
/// served to Management only, so for other peers it isn't negotiated at all. Holds the store's
/// <see cref="StoreLock"/> while it runs, so cooks publish through it instead of writing the folder.
/// </summary>
public sealed class AssetServerHost(
    AssetServerConfiguration configuration,
    LinkEndpointFactory factory,
    ILoggerFactory loggers) : IHostedService, QServerEventListener
{
    private const LinkRole Readers = LinkRole.Public | LinkRole.Cluster | LinkRole.Management;

    private readonly ILogger _logger = loggers.CreateLogger<AssetServerHost>();
    private LinkServer? _link;
    private StoreLock? _storeLock;

    public AssetServer? Server { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var folder = configuration.Store
                     ?? throw new InvalidOperationException($"{AssetServerConfiguration.Section}:Store is not set.");
        _storeLock = StoreLock.Acquire(folder, "the asset server");
        var blobs = new DiskBlobStore(folder);
        var catalogs = new CatalogStore(blobs, blobs.Root);
        var server = new AssetServer(blobs, catalogs, loggers.CreateLogger<AssetServer>());
        Server = server;

        _link = Serve(factory.CreateServer(configuration.Port), server);
        _link.Start(this);
        await _link.WaitForReady();
        _logger.LogInformation("Asset server on {EndPoint}, store {Store} at revision {Revision}",
            _link.LocalEndPoint, blobs.Root, catalogs.LatestRevision);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_link is not null) await _link.DisposeAsync();
        _storeLock?.Dispose();
    }

    /// <summary>The systems an asset server offers, with one <see cref="AssetServerSession"/> per connection.</summary>
    public static LinkServer Serve(LinkServer link, AssetServer server, LinkRole publishers = LinkRole.Management) => link
        .Serve<IAssetCatalog>(Readers, c => c.Session(() => CreateSession(server, c, publishers)))
        .Serve<IAssetTransfer>(Readers, c => c.Session(() => CreateSession(server, c, publishers)))
        .Serve<IAssetPublish>(publishers, c => c.Session(() => CreateSession(server, c, publishers)))
        .Calls<IAssetCatalogClient>(Readers)
        .Calls<IAssetTransferClient>(Readers)
        .Calls<IAssetPublishClient>(publishers);

    private static AssetServerSession CreateSession(AssetServer server, LinkServerConnection connection, LinkRole publishers) =>
        server.CreateSession(connection, (connection.Access.Roles & publishers) != 0);

    public void OnClientConnected(LinkServer server, LinkServerConnection connection) =>
        _logger.LogDebug("Asset client {Connection} connected as {Access}", connection, connection.Access);

    public void OnClientDisconnected(LinkServerConnection connection) =>
        _logger.LogDebug("Asset client {Connection} disconnected: {Reason}", connection, connection.LastDisconnect);

    public void OnConnectionFailed(LinkServer server, System.Net.IPEndPoint? connection, Exception exception) =>
        _logger.LogWarning(exception, "Asset client {EndPoint} failed to connect", connection);
}

public static class AssetServerServices
{
    /// <summary>Adds the asset server role: <see cref="AssetServerHost"/> and the client proxies it calls.</summary>
    public static IServiceCollection AddAssetServer(this IServiceCollection services, AssetServerConfiguration configuration)
    {
        services.AddSingleton(configuration);
        services.AddService<AssetServerHost>();
        services.AddAssetCatalogClientProxy();
        services.AddAssetTransferClientProxy();
        services.AddAssetPublishClientProxy();
        return services;
    }
}
