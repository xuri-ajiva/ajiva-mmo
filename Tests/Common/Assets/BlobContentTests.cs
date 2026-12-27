using Engine.Common.Core.Assets;
using Engine.Server.Core.Assets.Cooking;
using Xunit;

namespace Tests.Common.Assets;

public sealed class BlobContentTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ajiva-content-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Content_that_gets_smaller_is_stored_packed_and_read_back(bool onDisk)
    {
        IBlobStore store = onDisk ? new DiskBlobStore(_folder) : new MemoryBlobStore();
        u8[] content = [.. Enumerable.Range(0, 100_000).Select(i => (u8)(i / 100))];

        var blob = new CookSession(store).WriteBlob(AssetChannels.Render, 3, content);

        Assert.True(blob.Size < (u64)content.Length / 10);
        Assert.Equal((u64)content.Length, blob.ContentSize);
        Assert.Equal(content, BlobContent.Read(store, blob));
        using var stored = store.OpenRead(blob.Hash)!;
        Assert.Equal((i64)blob.Size, stored.Length);
    }

    [Fact]
    public void Content_that_does_not_is_stored_as_it_is()
    {
        var store = new MemoryBlobStore();
        var content = new u8[1000];
        new Random(1).NextBytes(content);

        var blob = new CookSession(store).WriteBlob(AssetChannels.Render, 0, content);

        Assert.False(blob.IsPacked);
        Assert.Equal((1000ul, 1000ul, BlobHash.Compute(content)), (blob.Size, blob.ContentSize, blob.Hash));
        Assert.Equal(content, BlobContent.Read(store, blob));
    }

    [Fact]
    public void A_blob_that_does_not_unpack_to_its_size_is_refused()
    {
        var store = new MemoryBlobStore();
        var blob = new CookSession(store).WriteBlob(AssetChannels.Render, 0, new u8[1000]);

        Assert.Throws<InvalidDataException>(() => BlobContent.Read(store, blob with { UnpackedSize = 999 }));
        Assert.Throws<InvalidDataException>(() => BlobContent.Read(store, blob with { UnpackedSize = 1001 }));
        Assert.Throws<AssetLoadException>(() => BlobContent.Read(new MemoryBlobStore(), blob));
    }
}
