using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets;
using Xunit;

namespace Tests.Common.Assets;

public sealed class StoreCleanupTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-cleanup").FullName;
    private readonly DiskBlobStore _blobs;
    private readonly CatalogStore _catalogs;

    public StoreCleanupTests()
    {
        _blobs = new DiskBlobStore(_folder);
        _catalogs = new CatalogStore(_blobs, _folder);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private AssetBlob Write(params u8[] bytes)
    {
        using var writer = _blobs.OpenWrite();
        writer.Write(bytes);
        return new AssetBlob(AssetChannels.Render, 0, writer.Commit(), (u64)bytes.Length);
    }

    private void Publish(params AssetBlob[] blobs) => _catalogs.Publish(new AssetCatalog(_catalogs.LatestRevision + 1,
        [new AssetEntry(AssetId.FromKey("asset"), AssetType.Mesh, "asset", blobs, [])]));

    [Fact]
    public void Only_what_the_newest_revisions_name_stays()
    {
        var (always, old, previous, current, stray) = (Write(1), Write(2, 2), Write(3), Write(4), Write(5, 5, 5));
        Publish(always, old);
        Publish(always, previous);
        Publish(always, current);

        var cleanup = StoreCleanup.Find(_blobs, _catalogs, keep: 2);

        Assert.Equal((2ul, 1ul), (cleanup.FirstKept, cleanup.Forgotten));
        Assert.Equal(5, cleanup.UsedBlobs); // Three and two catalogs.
        Assert.True(_blobs.Contains(old.Hash), "Finding must not delete.");

        using (var held = StoreLock.Acquire(_folder, "a test")) cleanup.Delete(_blobs, _catalogs, held);

        Assert.Equal([true, false, true, true, false],
            new[] { always, old, previous, current, stray }.Select(blob => _blobs.Contains(blob.Hash)));
        var reopened = new CatalogStore(_blobs, _folder);
        Assert.Equal((2ul, 3ul), (reopened.FirstRevision, reopened.LatestRevision));
        Assert.Null(reopened.Get(1));
        Assert.Equal(previous.Hash, reopened.Get(2)!.Entries[0].Blobs[1].Hash);
        Assert.Empty(StoreCleanup.Find(_blobs, reopened, keep: 2).Unused);

        reopened.Publish(new AssetCatalog(4, []));
        Assert.Equal(4ul, new CatalogStore(_blobs, _folder).LatestRevision);
    }

    [Fact]
    public void A_store_that_cannot_say_what_it_uses_is_left_alone()
    {
        Write(1);
        Assert.Throws<InvalidDataException>(() => StoreCleanup.Find(_blobs, _catalogs, keep: 1));

        Publish(Write(2));
        _blobs.Delete(_catalogs.HashOf(1));
        Assert.Throws<InvalidDataException>(() => StoreCleanup.Find(_blobs, new CatalogStore(_blobs, _folder), keep: 1));
    }
}
