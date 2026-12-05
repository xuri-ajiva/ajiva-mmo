using Common;
using Common.Networking.Link;
using Common.Networking.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Common.Assets;

/// <summary>Configuration section <c>Assets</c>.</summary>
public sealed class AssetClientConfiguration
{
    public const string Section = "Assets";

    /// <summary>The asset server, for example <c>quic://localhost:7779</c>. Without it the client loads no assets.</summary>
    public string? Address { get; set; }

    /// <summary>The cache folder. Without it the cache lives in memory and everything is downloaded each run.</summary>
    public string? CacheFolder { get; set; }
}

/// <summary>
/// Keeps the <see cref="AssetClient"/> connected to the asset server: connects, reconnects after a drop, and tells the
/// client when the connection comes and goes. Calls are dispatched on network threads, not in the frame loop, so
/// downloads don't wait for frames.
/// </summary>
public sealed class AssetConnection(
    AssetClient assets,
    AssetClientConfiguration configuration,
    LinkEndpointFactory factory,
    Instrumentation instrumentation,
    ILogger<AssetConnection> logger) : IHostedService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stopping = new();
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

        _link = factory.CreateClient();
        _link.HandlePacketsAsync();
        assets.Attach(_link);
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
        while (!token.IsCancellationRequested)
        {
            var disconnected = new TaskCompletionSource<LinkDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDisconnected(LinkPeer _, LinkDisconnectInfo info) => disconnected.TrySetResult(info);
            link.Disconnected += OnDisconnected;
            try
            {
                try
                {
                    await link.ConnectAsync(instrumentation, address, token);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning("Asset server {Address} unreachable ({Reason}); retrying in {Delay}", address,
                        e.Message, RetryDelay);
                    await Task.Delay(RetryDelay, token);
                    continue;
                }

                logger.LogInformation("Connected to asset server {Address}", address);
                assets.OnConnected();
                var info = await disconnected.Task.WaitAsync(token);
                assets.OnDisconnected();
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
        services.AddSingleton(_ => configuration.CacheFolder is { } folder
            ? new AssetCache(new DiskBlobStore(folder), folder)
            : AssetCache.InMemory());
        services.AddAsRpcSystem<IAssetCatalogClient, AssetClient>();
        services.AddAsRpcSystem<IAssetTransferClient, AssetClient>();
        services.AddAssetCatalogProxy();
        services.AddAssetTransferProxy();
        services.AddService<AssetConnection>();
        if (configuration.Address is not null)
            services.AddSingleton<IAssetSource>(provider => provider.GetRequiredService<AssetClient>());
        return services;
    }
}
