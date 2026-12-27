using Engine.Common.Core.Assets;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Tests.Common.Networking;
using Microsoft.Extensions.Logging.Abstractions;
using Engine.Server.Core.Assets;
using Xunit;

namespace Tests.Common.Assets;

/// <summary>An <see cref="AssetPublisher"/> against a real <see cref="AssetServer"/> over an in-memory connection.</summary>
public sealed class AssetPublisherTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ajiva-publish-" + Guid.NewGuid().ToString("N"));
    private readonly MemoryBlobStore _serverBlobs = new();
    private readonly MemoryBlobStore _localBlobs = new();
    private readonly CatalogStore _catalogs;
    private readonly AssetServer _server;
    private readonly AssetPublisher _publisher = new();
    private readonly CancellationTokenSource _deadline = LinkTestPeer.TestDeadline();
    private LinkTestPeer? _serverPeer;
    private LinkTestPeer? _clientPeer;
    private AssetServerSession? _session;

    public AssetPublisherTests()
    {
        _catalogs = new CatalogStore(_serverBlobs, _folder);
        _server = new AssetServer(_serverBlobs, _catalogs, NullLogger<AssetServer>.Instance);
        _catalogs.Publish(new AssetCatalog(1, []));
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

    private async Task ConnectAsync()
    {
        IRpcSystemDescriptor publish = RpcSystemDescriptors.Get<IAssetPublish>(),
            catalogClient = RpcSystemDescriptors.Get<IAssetCatalogClient>(),
            transferClient = RpcSystemDescriptors.Get<IAssetTransferClient>(),
            publishClient = RpcSystemDescriptors.Get<IAssetPublishClient>();
        // A session holds proxies for every client system, though only publishing is used here.
        _serverPeer = new LinkTestPeer([new(catalogClient), new(transferClient), new(publishClient)], []);
        _clientPeer = new LinkTestPeer([new(publish)], [new(publishClient, _publisher)]);

        var served = new LinkServedSystems();
        served.AddPerConnection(publish, LinkRole.Public, gated: false,
            connection => _session ??= _server.CreateSession(connection, canPublish: true));
        var called = new LinkCalledSystems();
        foreach (var descriptor in (IRpcSystemDescriptor[])[catalogClient, transferClient, publishClient])
            called.Add(descriptor.SystemId, LinkRole.Public);

        await LinkTestPeer.ConnectAsync(_clientPeer.Link, _serverPeer.Link,
            new(served, called, LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), Token);
        _serverPeer.Link.PollContinuously(_serverPeer);
        _clientPeer.Link.PollContinuously(_clientPeer);
        _publisher.Attach(_clientPeer);
        _publisher.OnConnected();
    }

    private AssetBlob Local(i32 length, i32 seed)
    {
        var bytes = new u8[length];
        new Random(seed).NextBytes(bytes);
        var hash = BlobHash.Compute(bytes);
        using var writer = _localBlobs.OpenWrite(hash);
        writer.Write(bytes);
        writer.Commit();
        return new AssetBlob(AssetChannels.Render, 0, hash, (u64)length);
    }

    private static AssetEntry Entry(string key, params AssetBlob[] blobs) =>
        new(AssetId.FromKey(key), AssetType.Texture, key, blobs, []);

    [Fact]
    public async Task Blobs_larger_than_the_credit_are_uploaded_and_known_ones_are_not_sent_again()
    {
        await ConnectAsync();
        // Larger than the server's outstanding credit, so the upload has to wait for more.
        var large = Local((i32)AssetTransferLimits.MaxOutstandingCredit + 5_000_000, 1);
        var small = Local(1000, 2);
        var empty = Local(0, 3);

        var revision = await _publisher.PublishAsync(1, [Entry("a", large, small), Entry("b", empty)], [], _localBlobs,
            Token);
        var again = await _publisher.PublishAsync(revision, [Entry("c", small)], [AssetId.FromKey("b")], _localBlobs,
            Token);

        Assert.Equal(2u, revision);
        Assert.Equal(3u, again);
        Assert.True(_serverBlobs.Contains(large.Hash) && _serverBlobs.Contains(small.Hash) && _serverBlobs.Contains(empty.Hash));
        var latest = _catalogs.Latest!;
        Assert.True(latest.TryGet(AssetId.FromKey("c"), out _));
        Assert.False(latest.TryGet(AssetId.FromKey("b"), out _));
    }

    [Fact]
    public async Task A_stale_base_revision_fails_the_publish()
    {
        await ConnectAsync();
        var stale = await Assert.ThrowsAsync<AssetPublishException>(() =>
            _publisher.PublishAsync(7, [Entry("a", Local(10, 1))], [], _localBlobs, Token));
        Assert.Contains("7", stale.Message);
    }

    [Fact]
    public async Task A_missing_local_blob_fails_the_publish()
    {
        await ConnectAsync();
        var absent = new AssetBlob(AssetChannels.Render, 0, BlobHash.Compute([9, 9]), 2);
        var missing = await Assert.ThrowsAsync<AssetPublishException>(() =>
            _publisher.PublishAsync(1, [Entry("b", absent)], [], _localBlobs, Token));
        Assert.Contains(absent.Hash.ToString(), missing.Message);
    }
}
