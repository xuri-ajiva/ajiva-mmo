using System.Buffers;
using System.Collections.Concurrent;

namespace Common.Assets;

/// <summary>
/// A blob store that only lives in memory, for tests and for a client that should download everything again without
/// writing to disk.
/// </summary>
public sealed class MemoryBlobStore : IBlobStore
{
    private readonly ConcurrentDictionary<BlobHash, u8[]> _blobs = new();

    public bool Contains(BlobHash hash) => _blobs.ContainsKey(hash);

    public Stream? OpenRead(BlobHash hash) =>
        _blobs.TryGetValue(hash, out var bytes) ? new MemoryStream(bytes, writable: false) : null;

    public BlobWriter OpenWrite(BlobHash? expected = null) => new Writer(this, expected);

    public bool Delete(BlobHash hash) => _blobs.TryRemove(hash, out _);

    public IEnumerable<BlobHash> Enumerate() => _blobs.Keys;

    private sealed class Writer(MemoryBlobStore store, BlobHash? expected) : BlobWriter(expected)
    {
        private readonly ArrayBufferWriter<u8> _buffer = new();

        protected override void WriteCore(ReadOnlySpan<u8> data) => _buffer.Write(data);

        protected override void CommitCore(BlobHash hash) => store._blobs.TryAdd(hash, _buffer.WrittenSpan.ToArray());

        protected override void AbortCore() { }
    }
}
