using System.Buffers;
using System.Collections.Concurrent;
using Interception;

namespace Common.Networking.Link;

/// <summary>
/// The buffers of all Link streams' pipes. A server's tick fills one or more per player at once and the network gives
/// them back from other threads; <see cref="MemoryPool{T}.Shared"/> keeps too few for that and allocates most anew.
/// </summary>
[ExcludeFromInterception]
internal sealed class LinkSegmentPool : MemoryPool<u8>
{
    /// <summary>Free buffers beyond this are left to the garbage collector.</summary>
    private const i64 MaxFreeBytes = 256 * 1024 * 1024;

    private readonly ConcurrentQueue<Segment> _free = new();
    private readonly i32 _segmentSize;
    private i32 _freeCount;

    public LinkSegmentPool(i32 segmentSize) => _segmentSize = segmentSize;

    public override i32 MaxBufferSize => _segmentSize;

    public override IMemoryOwner<u8> Rent(i32 minBufferSize = -1)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minBufferSize, _segmentSize);
        if (!_free.TryDequeue(out var segment)) return new Segment(this);
        Interlocked.Decrement(ref _freeCount);
        segment.Rented = true;
        return segment;
    }

    private void Return(Segment segment)
    {
        if (Interlocked.Increment(ref _freeCount) <= MaxFreeBytes / _segmentSize) _free.Enqueue(segment);
        else Interlocked.Decrement(ref _freeCount);
    }

    protected override void Dispose(bool disposing)
    {
    }

    private sealed class Segment(LinkSegmentPool pool) : IMemoryOwner<u8>
    {
        /// <summary>Pinned for life, as the transport pins what it sends anyway.</summary>
        private readonly u8[] _bytes = GC.AllocateUninitializedArray<u8>(pool._segmentSize, pinned: true);

        public bool Rented = true;
        public Memory<u8> Memory => _bytes;

        public void Dispose()
        {
            if (!Interlocked.Exchange(ref Rented, false)) return;
            pool.Return(this);
        }
    }
}
