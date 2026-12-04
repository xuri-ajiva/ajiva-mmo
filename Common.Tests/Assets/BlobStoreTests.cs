using Common.Assets;
using Xunit;

namespace Common.Tests.Assets;

/// <summary>The same contract for every store; disk-only behaviour is tested in <see cref="DiskBlobStoreTests"/>.</summary>
public abstract class BlobStoreTests
{
    protected abstract IBlobStore Store { get; }

    private static readonly u8[] Data = [1, 2, 3, 4, 5, 6, 7, 8, 9];

    private static u8[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private BlobHash Write(u8[] data, BlobHash? expected = null)
    {
        using var writer = Store.OpenWrite(expected);
        writer.Write(data.AsSpan(0, 4));
        writer.Write(data.AsSpan(4));
        return writer.Commit();
    }

    [Fact]
    public void A_committed_blob_is_readable_under_its_hash()
    {
        var hash = Write(Data);

        Assert.Equal(BlobHash.Compute(Data), hash);
        Assert.True(Store.Contains(hash));
        using var stream = Store.OpenRead(hash);
        Assert.NotNull(stream);
        Assert.Equal(Data, ReadAll(stream));
        Assert.Contains(hash, Store.Enumerate());
    }

    [Fact]
    public void A_missing_blob_reads_as_null()
    {
        var hash = BlobHash.Compute(Data);

        Assert.False(Store.Contains(hash));
        Assert.Null(Store.OpenRead(hash));
        Assert.False(Store.Delete(hash));
    }

    [Fact]
    public void Bytes_that_do_not_match_the_expected_hash_are_rejected_and_not_stored()
    {
        var expected = BlobHash.Compute([42]);

        Assert.Throws<InvalidDataException>(() => Write(Data, expected));
        Assert.False(Store.Contains(expected));
        Assert.False(Store.Contains(BlobHash.Compute(Data)));
    }

    [Fact]
    public void A_writer_disposed_without_commit_leaves_nothing()
    {
        using (var writer = Store.OpenWrite())
            writer.Write(Data);

        Assert.Empty(Store.Enumerate());
    }

    [Fact]
    public void Two_writers_of_the_same_blob_both_commit()
    {
        using var first = Store.OpenWrite();
        using var second = Store.OpenWrite();
        first.Write(Data);
        second.Write(Data);

        var a = first.Commit();
        var b = second.Commit();

        Assert.Equal(a, b);
        Assert.Single(Store.Enumerate());
    }

    [Fact]
    public void Writing_a_blob_the_store_has_still_checks_the_bytes()
    {
        var hash = Write(Data);

        Assert.Equal(hash, Write(Data, hash));
        Assert.Throws<InvalidDataException>(() => Write([9, 9, 9, 9, 9, 9], hash));
        Assert.True(Store.Contains(hash));
    }

    [Fact]
    public void A_deleted_blob_is_gone()
    {
        var hash = Write(Data);

        Assert.True(Store.Delete(hash));
        Assert.False(Store.Contains(hash));
        Assert.Empty(Store.Enumerate());
    }
}

public sealed class MemoryBlobStoreTests : BlobStoreTests
{
    protected override IBlobStore Store { get; } = new MemoryBlobStore();
}

public sealed class DiskBlobStoreTests : BlobStoreTests, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ajiva-blobs-" + Guid.NewGuid().ToString("N"));
    private readonly DiskBlobStore _store;

    public DiskBlobStoreTests() => _store = new DiskBlobStore(_root);

    protected override IBlobStore Store => _store;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_reader_keeps_reading_after_the_blob_is_deleted()
    {
        using var writer = _store.OpenWrite();
        writer.Write([10, 20, 30]);
        var hash = writer.Commit();

        using var reader = _store.OpenRead(hash)!;
        Assert.True(_store.Delete(hash));

        var buffer = new u8[3];
        reader.ReadExactly(buffer);
        Assert.Equal([10, 20, 30], buffer);
        Assert.False(_store.Contains(hash));
    }

    [Fact]
    public void No_temporary_files_remain_after_commit_or_abort()
    {
        using (var aborted = _store.OpenWrite())
            aborted.Write([1]);
        using (var committed = _store.OpenWrite())
        {
            committed.Write([2]);
            committed.Commit();
        }

        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "tmp")));
    }

    [Fact]
    public void A_second_store_on_the_same_folder_sees_the_blobs()
    {
        using var writer = _store.OpenWrite();
        writer.Write([7, 7, 7]);
        var hash = writer.Commit();

        var other = new DiskBlobStore(_root);
        Assert.True(other.Contains(hash));
        Assert.Contains(hash, other.Enumerate());
    }
}
