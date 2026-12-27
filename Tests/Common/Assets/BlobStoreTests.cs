using Engine.Common.Core.Assets;
using Xunit;

namespace Tests.Common.Assets;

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

    [Fact]
    public void Sized_write_stores_exact_bytes_and_exposes_direct_memory()
    {
        var store = new MemoryBlobStore();
        u8[] payload = [11, 22, 33, 44, 55, 66, 77];
        var expected = BlobHash.Compute(payload);

        using var writer = store.OpenWrite(expected, (u64)payload.Length);
        writer.Write(payload.AsSpan(0, 3));
        writer.Write(payload.AsSpan(3));
        Assert.Equal(expected, writer.Commit());

        Assert.True(store.TryGetBytes(expected, out var bytes));
        Assert.Equal(payload, bytes.ToArray());
    }
}

public sealed class ReadOnlyAndLayeredBlobStoreTests : IDisposable
{
    private readonly string _backingRoot = Path.Combine(Path.GetTempPath(), "ajiva-ro-blobs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_backingRoot))
            Directory.Delete(_backingRoot, recursive: true);
    }

    [Fact]
    public void Read_only_store_reads_backing_blobs_without_creating_temp_or_allowing_writes()
    {
        var writerStore = new DiskBlobStore(_backingRoot);
        u8[] data = [1, 2, 3, 4, 5];
        BlobHash hash;
        using (var writer = writerStore.OpenWrite())
        {
            writer.Write(data);
            hash = writer.Commit();
        }

        var readOnly = new ReadOnlyDiskBlobStore(_backingRoot);
        Assert.True(readOnly.Contains(hash));
        Assert.Contains(hash, readOnly.Enumerate());
        using (var stream = readOnly.OpenRead(hash))
        {
            Assert.NotNull(stream);
            var actual = new u8[data.Length];
            stream.ReadExactly(actual);
            Assert.Equal(data, actual);
        }

        Assert.Throws<NotSupportedException>(() => readOnly.OpenWrite());
        Assert.Throws<NotSupportedException>(() => readOnly.Delete(hash));
    }

    [Fact]
    public void Read_only_store_on_missing_directory_does_not_create_it()
    {
        var missing = Path.Combine(_backingRoot, "does-not-exist");
        var readOnly = new ReadOnlyDiskBlobStore(missing);

        Assert.False(readOnly.Contains(BlobHash.Compute([1])));
        Assert.Null(readOnly.OpenRead(BlobHash.Compute([1])));
        Assert.Empty(readOnly.Enumerate());
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void Layered_store_reads_backing_and_directs_writes_and_deletes_to_local_only()
    {
        var disk = new DiskBlobStore(_backingRoot);
        u8[] backingData = [10, 20, 30];
        BlobHash backingHash;
        using (var writer = disk.OpenWrite())
        {
            writer.Write(backingData);
            backingHash = writer.Commit();
        }

        var local = new MemoryBlobStore();
        var layered = new LayeredBlobStore(new ReadOnlyDiskBlobStore(_backingRoot), local);

        // Backing blob is visible without copying to local.
        Assert.True(layered.Contains(backingHash));
        Assert.False(local.Contains(backingHash));

        // New writes go only to local and never touch backing.
        u8[] localData = [40, 50, 60];
        BlobHash localHash;
        using (var writer = layered.OpenWrite(null, (u64)localData.Length))
        {
            writer.Write(localData);
            localHash = writer.Commit();
        }

        Assert.True(local.Contains(localHash));
        Assert.False(disk.Contains(localHash));
        Assert.True(layered.TryGetBytes(localHash, out var mem));
        Assert.Equal(localData, mem.ToArray());

        // Deleting a backing blob through the layered store never removes it from backing.
        Assert.False(layered.Delete(backingHash));
        Assert.True(disk.Contains(backingHash));
        Assert.True(layered.Delete(localHash));
        Assert.False(layered.Contains(localHash));
    }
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
