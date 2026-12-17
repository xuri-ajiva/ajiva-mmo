using System.Diagnostics;
using Common.Assets;
using Common.Networking.Link;
using Common.Networking.Link.Auth;
using Common.Networking.Rpc;
using Common.Tests.Networking;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Assets;
using Server.Common.Assets.Cooking;
using Xunit;

namespace Common.Tests.Assets;

/// <summary>A <see cref="ShaderPublisher"/> against a real <see cref="AssetServer"/> over an in-memory connection.</summary>
public sealed class ShaderPublisherTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ajiva-shaders-" + Guid.NewGuid().ToString("N"));
    private readonly MemoryBlobStore _serverBlobs = new();
    private readonly CatalogStore _catalogs;
    private readonly AssetServer _server;
    private readonly AssetClient _client = new(AssetCache.InMemory(), NullLogger<AssetClient>.Instance);
    private readonly AssetPublisher _assetPublisher = new();
    private readonly ShaderPublisher _publisher;
    private readonly CancellationTokenSource _deadline = LinkTestPeer.TestDeadline();
    private LinkTestPeer? _serverPeer;
    private LinkTestPeer? _clientPeer;
    private AssetServerSession? _session;

    public ShaderPublisherTests()
    {
        _catalogs = new CatalogStore(_serverBlobs, _folder);
        _server = new AssetServer(_serverBlobs, _catalogs, NullLogger<AssetServer>.Instance);
        _publisher = new ShaderPublisher(new SessionPublisher(_client, _assetPublisher), NullLogger<ShaderPublisher>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        if (_clientPeer is not null) await _clientPeer.Link.DisposeAsync();
        if (_serverPeer is not null) await _serverPeer.Link.DisposeAsync();
        _session?.Dispose();
        _deadline.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private CancellationToken Token => _deadline.Token;

    /// <summary>Connects everything but the server's answers: they start with <see cref="StartServer"/>.</summary>
    private async Task ConnectAsync()
    {
        IRpcSystemDescriptor[] served = [RpcSystemDescriptors.Get<IAssetCatalog>(),
            RpcSystemDescriptors.Get<IAssetTransfer>(), RpcSystemDescriptors.Get<IAssetPublish>()];
        IRpcSystemDescriptor catalogClient = RpcSystemDescriptors.Get<IAssetCatalogClient>(),
            transferClient = RpcSystemDescriptors.Get<IAssetTransferClient>(),
            publishClient = RpcSystemDescriptors.Get<IAssetPublishClient>();
        _serverPeer = new LinkTestPeer([new(catalogClient), new(transferClient), new(publishClient)], []);
        _clientPeer = new LinkTestPeer([.. served.Select(descriptor => new RpcProxyRegistration(descriptor))],
            [new(catalogClient, _client), new(transferClient, _client), new(publishClient, _assetPublisher)]);

        var systems = new LinkServedSystems();
        foreach (var descriptor in served)
            systems.AddPerConnection(descriptor, LinkRole.Public, gated: false,
                connection => _session ??= _server.CreateSession(connection, canPublish: true));
        var called = new LinkCalledSystems();
        foreach (var descriptor in (IRpcSystemDescriptor[])[catalogClient, transferClient, publishClient])
            called.Add(descriptor.SystemId, LinkRole.Public);

        await LinkTestPeer.ConnectAsync(_clientPeer.Link, _serverPeer.Link,
            new(systems, called, LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), Token);
        _clientPeer.Link.PollContinuously(_clientPeer);
        _client.Attach(_clientPeer);
        _assetPublisher.Attach(_clientPeer);
        _client.OnConnected();
        _assetPublisher.OnConnected();
    }

    private void StartServer() => _serverPeer!.Link.PollContinuously(_serverPeer);

    private string PublishedText(string name)
    {
        Assert.True(_catalogs.Latest!.TryGet(AssetId.FromKey(ShaderAssets.Key(name)), out var entry));
        using var stream = _serverBlobs.OpenRead(entry!.Blobs[0].Hash)!;
        var bytes = new u8[stream.Length];
        stream.ReadExactly(bytes);
        return MemoryPackSerializer.Deserialize<ShaderData>(bytes)!.Wgsl;
    }

    [Fact]
    public async Task Publishing_works_from_an_empty_store_and_builds_on_revisions_made_by_others()
    {
        await ConnectAsync();
        StartServer();

        await _publisher.Publish([new("Gizmo", 1, "a")], Stopwatch.GetTimestamp()).WaitAsync(Token);
        Assert.Equal((1u, null), (_publisher.Last!.Revision, _publisher.Last.Error));
        _server.Publish(1, [new AssetEntry(AssetId.FromKey("other"), AssetType.Texture, "other", [], [])], []);
        await _publisher.Publish([new("Gizmo", 1, "b")], Stopwatch.GetTimestamp()).WaitAsync(Token);

        Assert.Equal((3u, null), (_publisher.Last!.Revision, _publisher.Last.Error));
        Assert.Equal("b", PublishedText("Gizmo"));
        Assert.True(_catalogs.Latest!.TryGet(AssetId.FromKey("other"), out _));
    }

    [Fact]
    public async Task Publishes_asked_for_while_one_runs_become_one_with_the_newest_shaders()
    {
        await ConnectAsync();

        // The server doesn't answer yet, so the first publish is still running when the others arrive; it may have
        // been taken up with any of them.
        var run = _publisher.Publish([new("Gizmo", 1, "first")], Stopwatch.GetTimestamp());
        for (var i = 0; i < 10; i++)
            _ = _publisher.Publish([new("Gizmo", 1, $"edit {i}")], Stopwatch.GetTimestamp());
        Assert.True(_publisher.IsPublishing);
        StartServer();
        await run.WaitAsync(Token);

        Assert.InRange(_catalogs.LatestRevision, 1u, 2u);
        Assert.Equal("edit 9", PublishedText("Gizmo"));
    }

    [Fact]
    public async Task Sessions_published_at_the_same_time_all_get_a_revision()
    {
        await ConnectAsync();
        StartServer();
        var publisher = new SessionPublisher(_client, _assetPublisher);

        var revisions = await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
        {
            var session = new CookSession(new MemoryBlobStore());
            session.Add(new AssetEntry(AssetId.FromKey($"asset {i}"), AssetType.Texture, $"asset {i}",
                [session.WriteBlob(AssetChannels.Render, 0, [(u8)i])], []));
            return publisher.PublishAsync(session, Token);
        }));

        Assert.Equal(new HashSet<u64> { 1, 2, 3, 4, 5 }, revisions.ToHashSet());
        Assert.Equal(5, _catalogs.Latest!.Entries.Count);
    }

    [Fact]
    public async Task Without_a_connection_publishing_fails_at_once()
    {
        await _publisher.Publish([new("Gizmo", 1, "a")], Stopwatch.GetTimestamp()).WaitAsync(Token);

        Assert.False(_publisher.CanPublish);
        Assert.NotNull(_publisher.Last!.Error);
    }
}
