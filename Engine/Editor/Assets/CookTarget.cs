using Engine.Common.Core;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Networking.Transport.Quic;
using Microsoft.Extensions.Configuration;
using Engine.Server.Core.Assets;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Assets;

/// <summary>The cook can't publish where it was told to; <see cref="Exception.Message"/> says why.</summary>
internal sealed class CookTargetException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Where <see cref="CookCommand"/> publishes: a store folder it writes itself, or an asset server.</summary>
internal abstract class CookTarget : IAsyncDisposable
{
    /// <summary>Where the session writes blobs before they are published.</summary>
    public abstract IBlobStore Blobs { get; }

    /// <summary>The published assets prefabs may refer to by key, and their types.</summary>
    public abstract IReadOnlyDictionary<AssetId, AssetType> Known { get; }

    /// <summary>Reads what is published.</summary>
    public abstract IAssetSource Assets { get; }

    /// <returns>The new revision and where it went, for the log.</returns>
    public abstract Task<(u64 Revision, string Where)> PublishAsync(CookSession session, CancellationToken token);

    public abstract ValueTask DisposeAsync();
}

/// <summary>Writes a store folder directly, holding its <see cref="StoreLock"/> from start to end.</summary>
internal sealed class StoreCookTarget : CookTarget
{
    private readonly StoreLock _lock;
    private readonly DiskBlobStore _blobs;
    private readonly CatalogStore _catalogs;
    private readonly AssetCatalog? _previous;

    /// <exception cref="CookTargetException">Someone else, usually an asset server, writes the store.</exception>
    public StoreCookTarget(string folder)
    {
        try
        {
            _lock = StoreLock.Acquire(folder, "a cook");
        }
        catch (StoreLockedException e)
        {
            throw new CookTargetException($"{e.Message} Publish to the asset server with --server instead.", e);
        }

        _blobs = new DiskBlobStore(folder);
        _catalogs = new CatalogStore(_blobs, _blobs.Root);
        _previous = _catalogs.Latest;
        Assets = new StoreAssetSource(folder);
        Known = _previous?.Entries.ToDictionary(entry => entry.Id, entry => entry.Type) ?? new Dictionary<AssetId, AssetType>();
    }

    public override IBlobStore Blobs => _blobs;
    public override IAssetSource Assets { get; }
    public override IReadOnlyDictionary<AssetId, AssetType> Known { get; }

    public override Task<(u64 Revision, string Where)> PublishAsync(CookSession session, CancellationToken token)
    {
        var catalog = session.BuildCatalog(_previous);
        var hash = _catalogs.Publish(catalog);
        return Task.FromResult((catalog.Revision, $"catalog {hash} in {_blobs.Root}"));
    }

    public override ValueTask DisposeAsync()
    {
        _lock.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Publishes to a running asset server over Link with a Management token minted from <c>Link__TokenKey</c>. Cooks
/// into memory; the server asks only for the blobs it doesn't have.
/// </summary>
internal sealed class ServerCookTarget : CookTarget
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);

    private readonly ServiceProvider _services;
    private readonly Instrumentation _instrumentation;
    private readonly LinkClient _link;
    private readonly AssetPublisher _publisher;
    private readonly string _address;
    private u64 _revision;
    private IReadOnlyDictionary<AssetId, AssetType> _known = new Dictionary<AssetId, AssetType>();

    private ServerCookTarget(ServiceProvider services, Instrumentation instrumentation, LinkClient link, string address)
    {
        _services = services;
        _instrumentation = instrumentation;
        _link = link;
        _address = address;
        _publisher = services.GetRequiredService<AssetPublisher>();
        Assets = services.GetRequiredService<AssetClient>();
    }

    public override IBlobStore Blobs { get; } = new MemoryBlobStore();
    public override IAssetSource Assets { get; }
    public override IReadOnlyDictionary<AssetId, AssetType> Known => _known;

    /// <exception cref="CookTargetException">No token key, or the server is unreachable.</exception>
    public static async Task<ServerCookTarget> ConnectAsync(string address, ILoggerFactory loggers, CancellationToken token)
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        configuration.UseLocalClusterKey(address);
        var services = new ServiceCollection()
            .AddSingleton(loggers)
            .AddLogging()
            .AddLink(link => link.AddQuic().UseTokenKey(configuration))
            .AddSingleton(AssetCache.InMemory())
            .AddAsRpcSystem<IAssetCatalogClient, AssetClient>()
            .AddAsRpcSystem<IAssetTransferClient, AssetClient>()
            .AddAsRpcSystem<IAssetPublishClient, AssetPublisher>()
            .AddAssetCatalogProxy()
            .AddAssetTransferProxy()
            .AddAssetPublishProxy()
            .BuildServiceProvider();

        var instrumentation = new Instrumentation("ajiva-cook", "1");
        LinkClient? link = null;
        try
        {
            var issuer = services.GetService<ILinkTokenIssuer>() ?? throw new CookTargetException(
                $"Publishing needs the Management role: set {LinkTokenSigner.ConfigurationKey.Replace(":", "__")} " +
                "to the cluster's token key (the Aspire app host shows it as the parameter link-token-key). " +
                "Only clusters on this computer are found without it.");
            link = services.GetRequiredService<LinkEndpointFactory>().CreateClient();
            link.AccessToken = issuer.Issue(new LinkTokenClaims(LinkRole.Management, []), TokenLifetime);
            link.HandlePacketsAsync();

            var assets = services.GetRequiredService<AssetClient>();
            var target = new ServerCookTarget(services, instrumentation, link, address);
            assets.Attach(link);
            target._publisher.Attach(link);
            link.Disconnected += (_, _) =>
            {
                assets.OnDisconnected();
                target._publisher.OnDisconnected();
            };

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ConnectTimeout);
            await link.ConnectAsync(instrumentation, address, timeout.Token);
            assets.OnConnected();
            target._publisher.OnConnected();
            var listing = await assets.ListAsync(AssetType.None, token: timeout.Token);
            target._revision = listing.Revision;
            target._known = listing.Assets.ToDictionary(asset => asset.Id, asset => asset.Type);
            return target;
        }
        catch (Exception e)
        {
            if (link is not null) await link.DisposeAsync();
            await services.DisposeAsync();
            instrumentation.Dispose();
            if (e is CookTargetException || token.IsCancellationRequested) throw;
            throw new CookTargetException(e is OperationCanceledException
                ? $"Asset server {address} did not answer within {ConnectTimeout.TotalSeconds:F0} s."
                : $"Asset server {address}: {e.Message}", e);
        }
    }

    public override async Task<(u64 Revision, string Where)> PublishAsync(CookSession session, CancellationToken token)
    {
        try
        {
            var revision = await _publisher.PublishAsync(_revision, [.. session.Entries], [], Blobs, token);
            return (revision, _address);
        }
        catch (AssetPublishException e)
        {
            throw new CookTargetException($"Asset server {_address}: {e.Message}", e);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await _link.DisposeAsync();
        await _services.DisposeAsync();
        _instrumentation.Dispose();
    }
}
