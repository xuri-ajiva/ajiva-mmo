using System.Security.Cryptography;

namespace Engine.Common.Core.Assets;

/// <summary>
/// Immutable blobs addressed by <see cref="BlobHash"/>. Several processes may share one store: writes become visible
/// only complete and under their hash, and two writers of the same blob are harmless because the bytes are the same.
/// </summary>
public interface IBlobStore
{
    bool Contains(BlobHash hash);

    /// <summary>The blob's bytes, or <c>null</c> when the store doesn't have it. The caller disposes the stream.</summary>
    Stream? OpenRead(BlobHash hash);

    /// <summary>
    /// Returns the blob's bytes directly without copying when the store already holds them in memory.
    /// </summary>
    bool TryGetBytes(BlobHash hash, out ReadOnlyMemory<u8> bytes)
    {
        bytes = default;
        return false;
    }

    /// <summary>
    /// Starts writing a blob. With <paramref name="expected"/>, <see cref="BlobWriter.Commit"/> rejects bytes that
    /// hash differently (a download); without it, the hash is whatever the bytes hash to (cooking). If the store
    /// already has <paramref name="expected"/>, the bytes are still checked but not stored again.
    /// </summary>
    BlobWriter OpenWrite(BlobHash? expected = null);

    /// <summary>Starts writing a blob whose total size is known up front, so in-memory stores can size their buffer once.</summary>
    BlobWriter OpenWrite(BlobHash? expected, u64 expectedSize) => OpenWrite(expected);

    /// <summary>
    /// Removes a blob. Readers that already opened it keep reading. Only one owner of a shared store (the asset
    /// server) deletes, after its grace period.
    /// </summary>
    /// <returns><c>false</c> when the store didn't have it.</returns>
    bool Delete(BlobHash hash);

    /// <summary>Every blob in the store, in no particular order.</summary>
    IEnumerable<BlobHash> Enumerate();
}

/// <summary>
/// One blob being written: <see cref="Write"/> the bytes in order, then <see cref="Commit"/>. Disposing without
/// committing discards everything written. Not thread safe.
/// </summary>
public abstract class BlobWriter : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _finished;

    protected BlobWriter(BlobHash? expected) => Expected = expected;

    public BlobHash? Expected { get; }

    /// <summary>Bytes written so far.</summary>
    public u64 Length { get; private set; }

    public void Write(ReadOnlySpan<u8> data)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _hash.AppendData(data);
        Length += (u64)data.Length;
        WriteCore(data);
    }

    /// <summary>Makes the blob visible in the store under its hash and returns that hash.</summary>
    /// <exception cref="InvalidDataException">The bytes don't hash to <see cref="Expected"/>; nothing is stored.</exception>
    public BlobHash Commit()
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _finished = true;

        Span<u8> digest = stackalloc u8[BlobHash.Size];
        _hash.GetHashAndReset(digest);
        var hash = BlobHash.FromDigest(digest);
        if (Expected is { } expected && expected != hash)
        {
            AbortCore();
            throw new InvalidDataException($"Blob was expected to hash to {expected} but hashes to {hash} ({Length} bytes).");
        }

        CommitCore(hash);
        return hash;
    }

    public void Dispose()
    {
        if (!_finished)
        {
            _finished = true;
            AbortCore();
        }

        _hash.Dispose();
        GC.SuppressFinalize(this);
    }

    protected abstract void WriteCore(ReadOnlySpan<u8> data);

    /// <summary>Publishes the bytes written under <paramref name="hash"/>. Called once, after the hash was checked.</summary>
    protected abstract void CommitCore(BlobHash hash);

    /// <summary>Throws away everything written. Called once, instead of <see cref="CommitCore"/>.</summary>
    protected abstract void AbortCore();
}
