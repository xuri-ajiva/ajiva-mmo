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

/// <summary>The asset server's Link systems over an in-memory connection: closures, downloads and publishing.</summary>
public sealed class AssetServerTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ajiva-assets-" + Guid.NewGuid().ToString("N"));
    private readonly MemoryBlobStore _blobs = new();
    private readonly CatalogStore _catalogs;
    private readonly AssetServer _server;
    private readonly CancellationTokenSource _deadline = LinkTestPeer.TestDeadline();
    private readonly FakeClient _client = new();
    private LinkTestPeer? _serverPeer;
    private LinkTestPeer? _clientPeer;
    private AssetServerSession? _session;

    public AssetServerTests()
    {
        _catalogs = new CatalogStore(_blobs, _folder);
        _server = new AssetServer(_blobs, _catalogs, NullLogger<AssetServer>.Instance);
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

    /// <summary>Connects one client whose session may publish; the server calls back on the fake client.</summary>
    private async Task ConnectAsync()
    {
        IRpcSystemDescriptor catalog = RpcSystemDescriptors.Get<IAssetCatalog>(),
            transfer = RpcSystemDescriptors.Get<IAssetTransfer>(),
            publish = RpcSystemDescriptors.Get<IAssetPublish>(),
            catalogClient = RpcSystemDescriptors.Get<IAssetCatalogClient>(),
            transferClient = RpcSystemDescriptors.Get<IAssetTransferClient>(),
            publishClient = RpcSystemDescriptors.Get<IAssetPublishClient>();

        _serverPeer = new LinkTestPeer([new(catalogClient), new(transferClient), new(publishClient)], []);
        _clientPeer = new LinkTestPeer([new(catalog), new(transfer), new(publish)],
            [new(catalogClient, _client), new(transferClient, _client), new(publishClient, _client)]);

        var served = new LinkServedSystems();
        foreach (var descriptor in (IRpcSystemDescriptor[])[catalog, transfer, publish])
            served.AddPerConnection(descriptor, LinkRole.Public, gated: false,
                connection => _session ??= _server.CreateSession(connection, canPublish: true));
        var called = new LinkCalledSystems();
        foreach (var descriptor in (IRpcSystemDescriptor[])[catalogClient, transferClient, publishClient])
            called.Add(descriptor.SystemId, LinkRole.Public);

        await LinkTestPeer.ConnectAsync(_clientPeer.Link, _serverPeer.Link,
            new(served, called, LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), Token);
        _serverPeer.Link.PollContinuously(_serverPeer);
        _clientPeer.Link.PollContinuously(_clientPeer);
    }

    private T Proxy<T>() where T : IRpcSystem => _clientPeer!.GetProxy<T>();

    private AssetBlob Store(u8[] bytes)
    {
        var hash = BlobHash.Compute(bytes);
        using var writer = _blobs.OpenWrite(hash);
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

    private static AssetEntry Entry(string key, params AssetBlob[] blobs) =>
        new(AssetId.FromKey(key), AssetType.Texture, key, blobs, []);

    [Fact]
    public async Task Closures_resolve_against_the_latest_or_a_given_revision()
    {
        var texture = Entry("texture", Store([1, 2, 3]));
        var level = new AssetEntry(AssetId.FromKey("level"), AssetType.Level, "level", [],
            [new AssetDependency(texture.Id, AssetChannels.Render)]);
        _catalogs.Publish(new AssetCatalog(1, [texture, level]));
        await ConnectAsync();

        Proxy<IAssetCatalog>().ResolveClosure(7, level.Id, 0, AssetChannels.Render);
        Proxy<IAssetCatalog>().ResolveClosure(8, AssetId.FromKey("unknown"), 0, AssetChannels.Render);
        Proxy<IAssetCatalog>().ResolveClosure(9, level.Id, 2, AssetChannels.Render);

        var closure = Assert.IsType<FakeClient.ClosureReceived>(await _client.NextCatalogEvent(Token));
        Assert.Equal(7u, closure.RequestId);
        Assert.Equal([texture.Id, level.Id], closure.Closure.Assets.Select(asset => asset.Id));
        Assert.Equal(8u, Assert.IsType<FakeClient.FailedReceived>(await _client.NextCatalogEvent(Token)).RequestId);
        Assert.Equal(9u, Assert.IsType<FakeClient.FailedReceived>(await _client.NextCatalogEvent(Token)).RequestId);
    }

    [Fact]
    public async Task Listings_filter_by_type_and_name_the_revision_they_came_from()
    {
        var texture = Entry("texture", Store([1, 2, 3]));
        var level = new AssetEntry(AssetId.FromKey("level"), AssetType.Level, "level", [], []);
        _catalogs.Publish(new AssetCatalog(1, [texture, level]));
        await ConnectAsync();

        Proxy<IAssetCatalog>().ListAssets(1, 0, AssetType.Level);
        Proxy<IAssetCatalog>().ListAssets(2, 1, AssetType.None);
        Proxy<IAssetCatalog>().ListAssets(3, 5, AssetType.None);

        var levels = Assert.IsType<FakeClient.AssetsReceived>(await _client.NextCatalogEvent(Token));
        Assert.Equal((1u, 1ul), (levels.RequestId, levels.Revision));
        Assert.Equal([new AssetSummary(level.Id, AssetType.Level, "level")], levels.Assets);
        var all = Assert.IsType<FakeClient.AssetsReceived>(await _client.NextCatalogEvent(Token));
        Assert.Equal(2, all.Assets.Length);
        Assert.Equal(3u, Assert.IsType<FakeClient.FailedReceived>(await _client.NextCatalogEvent(Token)).RequestId);
    }

    [Fact]
    public async Task An_empty_store_lists_as_revision_0_so_the_first_publish_can_build_on_it()
    {
        await ConnectAsync();

        Proxy<IAssetCatalog>().ListAssets(1, 0, AssetType.None);
        Proxy<IAssetCatalog>().ListAssets(2, 1, AssetType.None);

        var empty = Assert.IsType<FakeClient.AssetsReceived>(await _client.NextCatalogEvent(Token));
        Assert.Equal((1u, 0ul), (empty.RequestId, empty.Revision));
        Assert.Empty(empty.Assets);
        Assert.Equal(2u, Assert.IsType<FakeClient.FailedReceived>(await _client.NextCatalogEvent(Token)).RequestId);
    }

    [Fact]
    public async Task Blobs_arrive_in_pieces_no_larger_than_the_credit_or_the_piece_size()
    {
        var small = Bytes(25, 1);
        var large = Bytes(40 * 1024 * 1024, 2);
        var smallBlob = Store(small);
        var largeBlob = Store(large);
        var missing = BlobHash.Compute([9, 9, 9]);
        await ConnectAsync();

        Proxy<IAssetTransfer>().Want([smallBlob.Hash, missing, largeBlob.Hash]);
        Proxy<IAssetTransfer>().Credit(10);
        var first = Assert.IsType<FakeClient.PieceReceived>(await _client.NextTransferEvent(Token));
        Assert.Equal((smallBlob.Hash, 0ul, 25ul, 10), (first.Blob, first.Offset, first.TotalSize, first.Data.Length));

        Proxy<IAssetTransfer>().Credit(15 + (u64)large.Length);
        var rest = Assert.IsType<FakeClient.PieceReceived>(await _client.NextTransferEvent(Token));
        Assert.Equal((10ul, 15), (rest.Offset, rest.Data.Length));
        Assert.Equal(small, (u8[])[.. first.Data, .. rest.Data]);

        Assert.Equal(missing, Assert.IsType<FakeClient.MissingReceived>(await _client.NextTransferEvent(Token)).Blob);

        // The credit is clamped to the most a client may have outstanding, which still covers the large blob.
        using var received = new MemoryStream();
        while (received.Length < large.Length)
        {
            var piece = Assert.IsType<FakeClient.PieceReceived>(await _client.NextTransferEvent(Token));
            Assert.Equal(largeBlob.Hash, piece.Blob);
            Assert.Equal((u64)received.Length, piece.Offset);
            Assert.InRange(piece.Data.Length, 1, AssetTransferLimits.PieceBytes);
            received.Write(piece.Data);
        }

        Assert.Equal(large, received.ToArray());
    }

    [Fact]
    public async Task A_publish_uploads_the_missing_blobs_and_notifies_followers()
    {
        var kept = Store(Bytes(100, 3));
        _catalogs.Publish(new AssetCatalog(1, [Entry("kept", kept)]));
        await ConnectAsync();
        Proxy<IAssetCatalog>().FollowRevisions(true);

        var upload = Bytes(3 * 1024 * 1024 + 7, 4);
        var uploadBlob = new AssetBlob(AssetChannels.Render, 0, BlobHash.Compute(upload), (u64)upload.Length);
        var entry = Entry("new", kept, uploadBlob);
        Proxy<IAssetPublish>().Publish(1, 1, [entry], []);

        var needed = Assert.IsType<FakeClient.NeedBlobsReceived>(await _client.NextPublishEvent(Token));
        Assert.Equal([uploadBlob.Hash], needed.Blobs);
        Assert.True(await _client.PublishCredit.Reader.ReadAsync(Token) >= (u64)upload.Length);
        for (var offset = 0; offset < upload.Length; offset += 1024 * 1024)
        {
            var length = Math.Min(1024 * 1024, upload.Length - offset);
            Proxy<IAssetPublish>().Piece(uploadBlob.Hash, (u64)offset, (u64)upload.Length, upload.AsSpan(offset, length));
        }

        Assert.Equal(new FakeClient.PublishedReceived(1, 2), await _client.NextPublishEvent(Token));
        var notified = Assert.IsType<FakeClient.RevisionReceived>(await _client.NextCatalogEvent(Token));
        Assert.Equal(2ul, notified.Revision);
        Assert.Equal([entry.Id], notified.Changed);
        Assert.True(_blobs.Contains(uploadBlob.Hash));
        Assert.True(_catalogs.Latest!.TryGet(entry.Id, out _));
        Assert.True(_catalogs.Latest.TryGet(AssetId.FromKey("kept"), out _));
    }

    [Fact]
    public async Task Followers_only_hear_of_assets_that_differ()
    {
        var (one, two) = (Store(Bytes(100, 1)), Store(Bytes(100, 2)));
        _catalogs.Publish(new AssetCatalog(1, [Entry("same", one), Entry("differs", one)]));
        await ConnectAsync();
        Proxy<IAssetCatalog>().FollowRevisions(true);
        // Publishing is another system, whose calls may overtake this one: wait until the server has answered here.
        Proxy<IAssetCatalog>().ListAssets(1, 0, AssetType.None);
        Assert.IsType<FakeClient.AssetsReceived>(await _client.NextCatalogEvent(Token));

        Proxy<IAssetPublish>().Publish(1, 1, [Entry("same", one), Entry("differs", two), Entry("new", one)], []);

        var notified = Assert.IsType<FakeClient.RevisionReceived>(await _client.NextCatalogEvent(Token));
        Assert.Equal([AssetId.FromKey("differs"), AssetId.FromKey("new")], notified.Changed);
    }

    [Fact]
    public async Task A_publish_on_a_stale_revision_is_rejected()
    {
        _catalogs.Publish(new AssetCatalog(1, []));
        await ConnectAsync();

        Proxy<IAssetPublish>().Publish(3, 0, [Entry("x", Store([1]))], []);

        Assert.Equal(3u, Assert.IsType<FakeClient.RejectedReceived>(await _client.NextPublishEvent(Token)).RequestId);
        Assert.Equal(1u, _catalogs.LatestRevision);
    }

    [Fact]
    public async Task A_blob_that_does_not_match_its_hash_rejects_the_publish_and_the_connection_carries_on()
    {
        await ConnectAsync();
        u8[] declared = [1, 2, 3, 4];
        var blob = new AssetBlob(AssetChannels.Render, 0, BlobHash.Compute(declared), 4);

        Proxy<IAssetPublish>().Publish(1, 0, [Entry("bad", blob)], []);
        Assert.IsType<FakeClient.NeedBlobsReceived>(await _client.NextPublishEvent(Token));
        Proxy<IAssetPublish>().Piece(blob.Hash, 0, 4, [4, 3, 2, 1]);
        Assert.Equal(1u, Assert.IsType<FakeClient.RejectedReceived>(await _client.NextPublishEvent(Token)).RequestId);
        Assert.False(_blobs.Contains(blob.Hash));

        Proxy<IAssetPublish>().Publish(2, 0, [], []);
        Assert.Equal(new FakeClient.PublishedReceived(2, 1), await _client.NextPublishEvent(Token));
        Assert.False(_clientPeer!.Link.IsClosed);
    }

    /// <summary>Records every callback; each callback system has its own channel because only those are ordered.</summary>
    private sealed class FakeClient : IAssetCatalogClient, IAssetTransferClient, IAssetPublishClient
    {
        public sealed record ClosureReceived(u32 RequestId, AssetClosure Closure);
        public sealed record FailedReceived(u32 RequestId, string Reason);
        public sealed record AssetsReceived(u32 RequestId, u64 Revision, AssetSummary[] Assets);
        public sealed record RevisionReceived(u64 Revision, AssetId[] Changed);
        public sealed record OfferReceived(BlobHash[] Blobs);
        public sealed record PieceReceived(BlobHash Blob, u64 Offset, u64 TotalSize, u8[] Data);
        public sealed record MissingReceived(BlobHash Blob);
        public sealed record NeedBlobsReceived(u32 RequestId, BlobHash[] Blobs);
        public sealed record PublishedReceived(u32 RequestId, u64 Revision);
        public sealed record RejectedReceived(u32 RequestId, string Reason);

        private readonly Channel<object> _catalog = Channel.CreateUnbounded<object>();
        private readonly Channel<object> _transfer = Channel.CreateUnbounded<object>();
        private readonly Channel<object> _publish = Channel.CreateUnbounded<object>();

        public Channel<u64> PublishCredit { get; } = Channel.CreateUnbounded<u64>();

        public ValueTask<object> NextCatalogEvent(CancellationToken token) => _catalog.Reader.ReadAsync(token);
        public ValueTask<object> NextTransferEvent(CancellationToken token) => _transfer.Reader.ReadAsync(token);
        public ValueTask<object> NextPublishEvent(CancellationToken token) => _publish.Reader.ReadAsync(token);

        public void Closure(u32 requestId, AssetClosure closure) => _catalog.Writer.TryWrite(new ClosureReceived(requestId, closure));
        void IAssetCatalogClient.Failed(u32 requestId, string reason) => _catalog.Writer.TryWrite(new FailedReceived(requestId, reason));
        public void Assets(u32 requestId, u64 revision, AssetSummary[] assets) => _catalog.Writer.TryWrite(new AssetsReceived(requestId, revision, assets));
        public void RevisionPublished(u64 revision, ReadOnlySpan<AssetId> changed) => _catalog.Writer.TryWrite(new RevisionReceived(revision, changed.ToArray()));
        public void Offer(ReadOnlySpan<BlobHash> blobs) => _catalog.Writer.TryWrite(new OfferReceived(blobs.ToArray()));

        public void Piece(BlobHash blob, u64 offset, u64 totalSize, ReadOnlySpan<u8> data) =>
            _transfer.Writer.TryWrite(new PieceReceived(blob, offset, totalSize, data.ToArray()));
        public void Missing(BlobHash blob) => _transfer.Writer.TryWrite(new MissingReceived(blob));

        public void NeedBlobs(u32 requestId, ReadOnlySpan<BlobHash> blobs) => _publish.Writer.TryWrite(new NeedBlobsReceived(requestId, blobs.ToArray()));
        public void Credit(u64 bytes) => PublishCredit.Writer.TryWrite(bytes);
        public void Published(u32 requestId, u64 revision) => _publish.Writer.TryWrite(new PublishedReceived(requestId, revision));
        public void Rejected(u32 requestId, string reason) => _publish.Writer.TryWrite(new RejectedReceived(requestId, reason));
    }
}
