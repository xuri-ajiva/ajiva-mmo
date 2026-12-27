using Engine.Editor.Assets;
using Engine.Common.Core.Assets;
using Xunit;

namespace Tests.Editor;

public sealed class ThumbnailCacheTests
{
    [Fact]
    public void ThumbnailCache_time_slices_generation_invalidates_by_BlobHash_and_releases_on_dispose()
    {
        var produced = 0;
        var released = 0;
        var cache = new ThumbnailCache<i32>(
            produce: (_, _) => ++produced,
            release: _ => released++,
            maxPerFrame: 2);

        var h1 = BlobHash.Compute("v1"u8);
        var h2 = BlobHash.Compute("v2"u8);
        var h3 = BlobHash.Compute("v3"u8);

        Assert.False(cache.TryGetOrQueue(h1, AssetType.Mesh, out _));
        Assert.False(cache.TryGetOrQueue(h2, AssetType.Material, out _));
        Assert.False(cache.TryGetOrQueue(h3, AssetType.Texture, out _));
        // Duplicate queue for h1 must not double-enqueue.
        Assert.False(cache.TryGetOrQueue(h1, AssetType.Mesh, out _));
        Assert.Equal(3, cache.PendingCount);

        // First frame generates at most 2.
        Assert.Equal(2, cache.ProcessFrame());
        Assert.Equal(2, cache.ReadyCount);
        Assert.Equal(1, cache.PendingCount);
        Assert.True(cache.TryGetOrQueue(h1, AssetType.Mesh, out var id1));
        Assert.Equal(1, id1);

        // Second frame finishes the 3rd.
        Assert.Equal(1, cache.ProcessFrame());
        Assert.Equal(3, cache.ReadyCount);
        Assert.Equal(0, cache.PendingCount);

        // Republished asset has a new BlobHash -> automatically misses cache and queues.
        var h1Republished = BlobHash.Compute("v1-updated"u8);
        Assert.False(cache.TryGetOrQueue(h1Republished, AssetType.Mesh, out _));
        Assert.Equal(1, cache.ProcessFrame());
        Assert.True(cache.TryGetOrQueue(h1Republished, AssetType.Mesh, out var idUpdated));
        Assert.NotEqual(id1, idUpdated);

        cache.Dispose();
        Assert.Equal(4, released);
        Assert.Equal(0, cache.ReadyCount);
    }
}
