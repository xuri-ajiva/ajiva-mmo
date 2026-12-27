using System.Threading.Channels;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Tests.Common.Networking;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets;
using Xunit;

namespace Tests.Common.Assets;

/// <summary>An <see cref="AssetClient"/> against a real <see cref="AssetServer"/> over an in-memory connection.</summary>
public sealed class AssetClientTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ajiva-asset-client-" + Guid.NewGuid().ToString("N"));
    private readonly MemoryBlobStore _serverBlobs = new();
    private readonly CatalogStore _catalogs;
    private readonly AssetServer _server;
    private readonly CancellationTokenSource _deadline = LinkTestPeer.TestDeadline();
    private AssetCache _cache;
    private AssetClient _client;
    private LinkTestPeer? _serverPeer;
    private LinkTestPeer? _clientPeer;
    private AssetServerSession? _session;

    public AssetClientTests()
    {
        _catalogs = new CatalogStore(_serverBlobs, Path.Combine(_folder, "server"));
        _server = new AssetServer(_serverBlobs, _catalogs, NullLogger<AssetServer>.Instance);
        _cache = new AssetCache(new MemoryBlobStore(), Path.Combine(_folder, "client"));
        _client = new AssetClient(_cache, NullLogger<AssetClient>.Instance);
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

    /// <summary>Connects and attaches the client, without telling it it's connected.</summary>
    private async Task AttachAsync()
    {
        IRpcSystemDescriptor catalog = RpcSystemDescriptors.Get<IAssetCatalog>(),
            transfer = RpcSystemDescriptors.Get<IAssetTransfer>(),
            catalogClient = RpcSystemDescriptors.Get<IAssetCatalogClient>(),
            transferClient = RpcSystemDescriptors.Get<IAssetTransferClient>();

        _serverPeer = new LinkTestPeer([new(catalogClient), new(transferClient)], []);
        _clientPeer = new LinkTestPeer([new(catalog), new(transfer)],
            [new(catalogClient, _client), new(transferClient, _client)]);

        var served = new LinkServedSystems();
        foreach (var descriptor in (IRpcSystemDescriptor[])[catalog, transfer])
            served.AddPerConnection(descriptor, LinkRole.Public, gated: false,
                connection => _session ??= _server.CreateSession(connection, canPublish: false));
        var called = new LinkCalledSystems();
        called.Add(catalogClient.SystemId, LinkRole.Public);
        called.Add(transferClient.SystemId, LinkRole.Public);

        await LinkTestPeer.ConnectAsync(_clientPeer.Link, _serverPeer.Link,
            new(served, called, LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), Token);
        _serverPeer.Link.PollContinuously(_serverPeer);
        _clientPeer.Link.PollContinuously(_clientPeer);
        _client.Attach(_clientPeer);
    }

    private async Task ConnectAsync()
    {
        await AttachAsync();
        _client.OnConnected();
    }

    private AssetBlob Store(u8[] bytes)
    {
        var hash = BlobHash.Compute(bytes);
        using var writer = _serverBlobs.OpenWrite(hash);
        writer.Write(bytes);
        writer.Commit();
        return new AssetBlob(AssetChannels.Render, 0, hash, (u64)bytes.Length);
    }

    private static u8[] Bytes(i32 length, i32 seed)
    {
        var bytes = new u8[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>Revision 1: a level that depends on a small and a 40 MiB texture.</summary>
    private (AssetEntry Level, AssetBlob Small, AssetBlob Large) PublishLevel()
    {
        var small = Store(Bytes(1000, 1));
        var large = Store(Bytes(40 * 1024 * 1024, 2));
        var smallTexture = new AssetEntry(AssetId.FromKey("small"), AssetType.Texture, "small", [small], []);
        var largeTexture = new AssetEntry(AssetId.FromKey("large"), AssetType.Texture, "large", [large], []);
        var level = new AssetEntry(AssetId.FromKey("level"), AssetType.Level, "level", [],
            [new(smallTexture.Id, AssetChannels.Render), new(largeTexture.Id, AssetChannels.Render)]);
        _catalogs.Publish(new AssetCatalog(1, [smallTexture, largeTexture, level]));
        return (level, small, large);
    }

    [Fact]
    public async Task A_load_fetches_the_missing_blobs_once()
    {
        var (level, small, large) = PublishLevel();
        await ConnectAsync();

        var loads = await Task.WhenAll(
            _client.LoadAsync(level.Id, 0, AssetChannels.Render, token: Token),
            _client.LoadAsync(level.Id, 0, AssetChannels.Render, token: Token));
        var again = await _client.LoadAsync(level.Id, 0, AssetChannels.Render, token: Token);

        Assert.All(loads, closure => Assert.Equal(1u, closure.Revision));
        Assert.Equal(3, again.Assets.Count);
        Assert.True(_cache.Blobs.Contains(small.Hash));
        Assert.True(_cache.Blobs.Contains(large.Hash));
        var stats = _client.Stats;
        Assert.Equal(2u, stats.BlobsReceived);
        Assert.Equal(small.Size + large.Size, stats.BytesReceived);
        Assert.Equal(0, stats.QueuedBlobs);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task Released_blobs_leave_memory_but_not_the_disk_and_can_be_had_again(bool onDisk, u32 downloads)
    {
        if (!onDisk) _client = new AssetClient(_cache = AssetCache.InMemory(), NullLogger<AssetClient>.Instance);
        var blob = Store(Bytes(1000, 1));
        await ConnectAsync();
        await _client.FetchAsync([blob.Hash], Token);

        _client.Release(blob.Hash);
        Assert.Equal(onDisk, _cache.Blobs.Contains(blob.Hash));

        await _client.FetchAsync([blob.Hash], Token);
        Assert.True(_cache.Blobs.Contains(blob.Hash));
        Assert.Equal(downloads, _client.Stats.BlobsReceived);
    }

    [Fact]
    public async Task A_listing_asked_for_while_offline_is_answered_after_connecting()
    {
        var (level, _, _) = PublishLevel();
        await AttachAsync();

        var listing = _client.ListAsync(AssetType.Level, token: Token);
        Assert.False(listing.IsCompleted);
        _client.OnConnected();

        var result = await listing;
        Assert.Equal(1u, result.Revision);
        Assert.Equal([new AssetSummary(level.Id, AssetType.Level, "level")], result.Assets);
        await Assert.ThrowsAsync<AssetLoadException>(() => _client.ListAsync(AssetType.None, 9, Token));
    }

    [Fact]
    public async Task Unknown_roots_and_missing_blobs_fail_the_load()
    {
        var absent = BlobHash.Compute([7, 7, 7]);
        var broken = new AssetEntry(AssetId.FromKey("broken"), AssetType.Texture, "broken",
            [new AssetBlob(AssetChannels.Render, 0, absent, 3)], []);
        _catalogs.Publish(new AssetCatalog(1, [broken]));
        await ConnectAsync();

        await Assert.ThrowsAsync<AssetLoadException>(() =>
            _client.LoadAsync(AssetId.FromKey("nothing"), 0, AssetChannels.Render, token: Token));
        await Assert.ThrowsAsync<AssetLoadException>(() =>
            _client.LoadAsync(broken.Id, 0, AssetChannels.Render, token: Token));
    }

    [Fact]
    public async Task Requests_made_while_disconnected_go_out_on_connect_and_cached_closures_answer_offline()
    {
        var (level, _, _) = PublishLevel();
        await AttachAsync();

        var load = _client.LoadAsync(level.Id, 0, AssetChannels.Render, token: Token);
        Assert.False(load.IsCompleted);
        _client.OnConnected();
        await load;

        _client.OnDisconnected();
        var offline = await _client.LoadAsync(level.Id, 0, AssetChannels.Render, token: Token);
        Assert.Equal(1u, offline.Revision);
        Assert.False(_client.ResolveAsync(level.Id, 2, AssetChannels.Render, Token).IsCompleted);

        // The closure pointer survives a restart of the client.
        var restarted = new AssetCache(_cache.Blobs, Path.Combine(_folder, "client"));
        Assert.Equal(1u, restarted.LastClosure(level.Id, AssetChannels.Render)?.Revision);
    }

    [Fact]
    public async Task Followers_hear_about_new_revisions()
    {
        _catalogs.Publish(new AssetCatalog(1, []));
        await ConnectAsync();
        var follower = new Follower();
        var left = new Follower();
        _client.Follow(follower);
        _client.Follow(left);
        _client.Unfollow(left);

        // The follow request must reach the server before the publish; a closure round trip on the same system orders it.
        await Assert.ThrowsAsync<AssetLoadException>(() => _client.ResolveAsync(AssetId.FromKey("x"), 0, AssetChannels.Render, Token));
        var entry = new AssetEntry(AssetId.FromKey("new"), AssetType.Texture, "new", [Store([1, 2])], []);
        _server.Publish(1, [entry], []);

        var (revision, changed) = await follower.Heard.Reader.ReadAsync(Token);
        Assert.Equal(2u, revision);
        Assert.Equal([entry.Id], changed);
        Assert.Equal(2u, _client.LatestRevision);
        Assert.False(left.Heard.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Followers_are_told_to_look_again_after_connecting()
    {
        await AttachAsync();
        var follower = new Follower();
        _client.Follow(follower);

        _client.OnConnected();

        Assert.True(follower.Heard.Reader.TryRead(out var heard));
        Assert.Equal((0u, null), heard);
    }

    private sealed class Follower : IAssetRevisionListener
    {
        public Channel<(u64 Revision, IReadOnlySet<AssetId>? Changed)> Heard { get; } =
            Channel.CreateUnbounded<(u64, IReadOnlySet<AssetId>?)>();

        public void OnRevision(u64 revision, IReadOnlySet<AssetId>? changed) => Heard.Writer.TryWrite((revision, changed));
    }

    [Fact]
    public void Downloads_report_their_progress_in_the_order_wanted()
    {
        u8[] first = Bytes(100, 3), second = Bytes(10, 4);
        BlobHash firstHash = BlobHash.Compute(first), secondHash = BlobHash.Compute(second);
        _ = _client.FetchAsync([firstHash, secondHash], Token);

        ((IAssetTransferClient)_client).Piece(firstHash, 0, 100, first.AsSpan(0, 40));

        Assert.Equal([new AssetDownloadInfo(firstHash, 40, 100), new AssetDownloadInfo(secondHash, 0, 0)],
            _client.Downloads(10));
        Assert.Single(_client.Downloads(1));
    }
}
