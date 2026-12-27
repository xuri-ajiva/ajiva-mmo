using Engine.Common.Core;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Assets;

/// <summary>Configuration section <c>Assets</c>.</summary>
public sealed class AssetClientConfiguration
{
    public const string Section = "Assets";

    /// <summary>The asset server, for example <c>quic://localhost:7779</c>. Without it the client loads no assets.</summary>
    public string? Address { get; set; }

    /// <summary>The cache folder. Without it the cache lives in memory and everything is downloaded each run.</summary>
    public string? CacheFolder { get; set; }

    /// <summary>
    /// Optional read-only blob store folder (such as a local asset server's store). Blobs found there are read directly
    /// without downloading over the network or writing to the folder; missing blobs fall back to the local cache.
    /// </summary>
    public string? ReadOnlyBlobFolder { get; set; }

    /// <summary>
    /// How much GPU memory meshes and textures may take, in megabytes. When it is full, what is far away stays coarse.
    /// Without it, a default for the platform.
    /// </summary>
    public u32? GpuMemory { get; set; }
}

/// <summary>
/// Keeps the <see cref="AssetClient"/> connected to the asset server: connects, reconnects after a drop, and tells the
/// client when the connection comes and goes. Calls are dispatched on network threads, not in the frame loop, so
/// downloads don't wait for frames.
/// </summary>
/// <param name="publisher">
/// Set by <see cref="AssetClientServices.AddAssetPublishing"/>. With it and a token key the connection asks for the
/// Management role and the publisher can publish over it; everyone else connects without a token.
/// </param>
public sealed class AssetConnection(
    AssetClient assets,
    AssetClientConfiguration configuration,
    LinkEndpointFactory factory,
    Instrumentation instrumentation,
    ILogger<AssetConnection> logger,
    AssetPublisher? publisher = null,
    ILinkTokenIssuer? tokenIssuer = null) : IHostedService
{
    /// <summary>Only checked in the handshake; every connection attempt mints a new one.</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stopping = new();
    private readonly AssetPublisher? _publisher = tokenIssuer is null ? null : publisher;
    private LinkClient? _link;
    private Task? _run;

    public bool IsConnected => _link?.IsConnected ?? false;
    public string? Address => configuration.Address;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (configuration.Address is not { } address)
        {
            logger.LogInformation("No asset server configured ({Section}:Address); assets won't load",
                AssetClientConfiguration.Section);
            return Task.CompletedTask;
        }

        if (publisher is not null && _publisher is null)
            logger.LogWarning("No {Key} configured, so publishing assets is off. Start through the Aspire app host or " +
                              "set the cluster's token key.", LinkTokenSigner.ConfigurationKey);

        _link = factory.CreateClient();
        _link.HandlePacketsAsync();
        assets.Attach(_link);
        _publisher?.Attach(_link);
        _run = RunAsync(_link, address, _stopping.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        if (_run is not null) await _run;
        if (_link is not null) await _link.DisposeAsync();
        _stopping.Dispose();
    }

    private async Task RunAsync(LinkClient link, string address, CancellationToken token)
    {
        var retryDelay = InitialRetryDelay;
        while (!token.IsCancellationRequested)
        {
            var disconnected = new TaskCompletionSource<LinkDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDisconnected(LinkPeer _, LinkDisconnectInfo info) => disconnected.TrySetResult(info);
            link.Disconnected += OnDisconnected;
            try
            {
                try
                {
                    if (_publisher is not null)
                        link.AccessToken = tokenIssuer!.Issue(new LinkTokenClaims(LinkRole.Management, []), TokenLifetime);
                    await link.ConnectAsync(instrumentation, address, token);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning("Asset server {Address} unreachable ({Reason}); retrying in {Delay}", address,
                        e.Message, retryDelay);
                    await Task.Delay(retryDelay, token);
                    retryDelay = TimeSpan.FromMilliseconds(Math.Min(retryDelay.TotalMilliseconds * 2, MaxRetryDelay.TotalMilliseconds));
                    continue;
                }

                retryDelay = InitialRetryDelay;
                logger.LogInformation("Connected to asset server {Address}", address);
                assets.OnConnected();
                _publisher?.OnConnected();
                var info = await disconnected.Task.WaitAsync(token);
                assets.OnDisconnected();
                _publisher?.OnDisconnected();
                logger.LogWarning("Asset server connection lost: {Reason}", info);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                link.Disconnected -= OnDisconnected;
            }
        }
    }
}

public static class AssetClientServices
{
    /// <summary>
    /// Adds the <see cref="AssetClient"/>, its cache and the connection that keeps it online. With an address it is
    /// also the <see cref="IAssetSource"/> the renderer loads levels from.
    /// </summary>
    public static IServiceCollection AddAssetClient(this IServiceCollection services, AssetClientConfiguration configuration)
    {
        services.AddSingleton(configuration);
        services.AddSingleton(_ =>
        {
            IBlobStore local = configuration.CacheFolder is { } folder
                ? new DiskBlobStore(folder)
                : new MemoryBlobStore();
            var blobs = configuration.ReadOnlyBlobFolder is { Length: > 0 } readOnlyFolder
                ? new LayeredBlobStore(new ReadOnlyDiskBlobStore(readOnlyFolder), local)
                : local;
            return new AssetCache(blobs, configuration.CacheFolder);
        });
        services.AddAsRpcSystem<IAssetCatalogClient, AssetClient>();
        services.AddAsRpcSystem<IAssetTransferClient, AssetClient>();
        services.AddAssetCatalogProxy();
        services.AddAssetTransferProxy();
        services.AddService<AssetConnection>();
        if (configuration.Address is not null)
            services.AddSingleton<IAssetSource>(provider => provider.GetRequiredService<AssetClient>());
        return services;
    }

    /// <summary>
    /// Adds the <see cref="AssetPublisher"/> and connects with the Management role, for tools that hold the cluster's
    /// token key. Goes with <see cref="AddAssetClient"/>.
    /// </summary>
    public static IServiceCollection AddAssetPublishing(this IServiceCollection services) => services
        .AddAsRpcSystem<IAssetPublishClient, AssetPublisher>()
        .AddAssetPublishProxy();
}
