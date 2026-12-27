using System.Buffers;
using System.Collections.Concurrent;

namespace Engine.Common.Core.Assets;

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

    public bool TryGetBytes(BlobHash hash, out ReadOnlyMemory<u8> bytes)
    {
        if (_blobs.TryGetValue(hash, out var array))
        {
            bytes = array;
            return true;
        }

        bytes = default;
        return false;
    }

    public BlobWriter OpenWrite(BlobHash? expected = null) => new Writer(this, expected);

    public BlobWriter OpenWrite(BlobHash? expected, u64 expectedSize) =>
        expectedSize is > 0 and <= i32.MaxValue
            ? new FixedSizeWriter(this, expected, (i32)expectedSize)
            : new Writer(this, expected);

    public bool Delete(BlobHash hash) => _blobs.TryRemove(hash, out _);

    public IEnumerable<BlobHash> Enumerate() => _blobs.Keys;

    private sealed class Writer(MemoryBlobStore store, BlobHash? expected) : BlobWriter(expected)
    {
        private readonly ArrayBufferWriter<u8> _buffer = new();

        protected override void WriteCore(ReadOnlySpan<u8> data) => _buffer.Write(data);

        protected override void CommitCore(BlobHash hash) => store._blobs.TryAdd(hash, _buffer.WrittenSpan.ToArray());

        protected override void AbortCore() { }
    }

    private sealed class FixedSizeWriter(MemoryBlobStore store, BlobHash? expected, i32 expectedSize) : BlobWriter(expected)
    {
        private u8[] _buffer = new u8[expectedSize];
        private i32 _written;

        protected override void WriteCore(ReadOnlySpan<u8> data)
        {
            if (_written + data.Length > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _written + data.Length));
            data.CopyTo(_buffer.AsSpan(_written));
            _written += data.Length;
        }

        protected override void CommitCore(BlobHash hash)
        {
            var result = _written == _buffer.Length ? _buffer : _buffer[.._written];
            store._blobs.TryAdd(hash, result);
        }

        protected override void AbortCore() { }
    }
}
