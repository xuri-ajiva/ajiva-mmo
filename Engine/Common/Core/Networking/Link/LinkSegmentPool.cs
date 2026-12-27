using System.Buffers;
using System.Collections.Concurrent;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Link;

/// <summary>
/// A piece of a stream's or a multiplexed connection's outbound data. Calls are written into it once and the transport
/// sends from it, so its memory is pinned.
/// </summary>
[ExcludeFromInterception]
internal sealed class LinkSendChunk(i32 size)
{
    private readonly u8[] _bytes = GC.AllocateUninitializedArray<u8>(size, pinned: true);

    public i32 Length { get; set; }

    /// <summary>What it counts for in <see cref="SendBuffer"/>: its calls, without the multiplexer's frame headers.</summary>
    public i64 Counted { get; set; }

    /// <summary>Where that is counted until the transport is done with the chunk. Calls of two budgets never share a chunk.</summary>
    public LinkSendBuffer? SendBuffer { get; set; }
    public LinkSendChunk? Next { get; set; }

    public i32 Remaining => _bytes.Length - Length;
    public Span<u8> Free => _bytes.AsSpan(Length);
    public ReadOnlyMemory<u8> Written => _bytes.AsMemory(0, Length);

    /// <summary>The transport is done with it, or it will never be sent.</summary>
    public void Release()
    {
        SendBuffer?.Add(-Counted);
        (Length, Counted, SendBuffer, Next) = (0, 0, null, null);
        LinkSegmentPool.Shared.Return(this);
    }

    /// <summary>Releases this one and all after it.</summary>
    public void ReleaseAll()
    {
        for (var chunk = this; chunk is not null;)
        {
            var next = chunk.Next;
            chunk.Release();
            chunk = next;
        }
    }
}

/// <summary>Chunks in the order they are sent. The last one still has room. Guarded by its owner's lock.</summary>
[ExcludeFromInterception]
internal sealed class LinkChunkQueue
{
    private LinkSendChunk? _first, _last;

    public i32 Count { get; private set; }
    public bool IsEmpty => _first is null;

    /// <summary>The last chunk if it has room for <paramref name="bytes"/>, or else a new one.</summary>
    public LinkSendChunk WithRoom(i32 bytes, LinkSendBuffer sendBuffer)
    {
        if (_last is { } last && last.SendBuffer == sendBuffer && last.Remaining >= bytes) return last;
        var chunk = LinkSegmentPool.Shared.RentChunk();
        chunk.SendBuffer = sendBuffer;
        if (_last is null) _first = chunk;
        else _last.Next = chunk;
        _last = chunk;
        Count++;
        return chunk;
    }

    public LinkSendChunk? Take()
    {
        if (_first is not { } chunk) return null;
        _first = chunk.Next;
        if (_first is null) _last = null;
        chunk.Next = null;
        Count--;
        return chunk;
    }

    /// <summary>Empties the queue. Release the chunks outside the lock.</summary>
    public LinkSendChunk? TakeAll()
    {
        var first = _first;
        (_first, _last, Count) = (null, null, 0);
        return first;
    }
}

/// <summary>
/// The buffers of all Link streams' pipes and send queues. A server's tick fills one or more per player at once
/// and the network gives them back from other threads; <see cref="MemoryPool{T}.Shared"/> keeps too few for that and
/// allocates most anew.
/// </summary>
[ExcludeFromInterception]
internal sealed class LinkSegmentPool : MemoryPool<u8>
{
    /// <summary>Free buffers beyond this are left to the garbage collector.</summary>
    private const i64 MaxFreeBytes = 256 * 1024 * 1024;

    /// <summary>
    /// Bigger segments allow bigger transport reads under load (fewer allocating ReadAsync calls) and fewer messages
    /// split across segments.
    /// </summary>
    public const i32 DefaultSegmentSize = 16 * 1024;

    public static new LinkSegmentPool Shared { get; } = new(DefaultSegmentSize);

    private readonly ConcurrentQueue<Segment> _free = new();
    private readonly ConcurrentQueue<LinkSendChunk> _freeChunks = new();
    private readonly i32 _segmentSize;
    private i32 _freeCount;
    private i32 _freeChunkCount;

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

    /// <summary>Give it back with <see cref="LinkSendChunk.Release"/>.</summary>
    public LinkSendChunk RentChunk()
    {
        if (!_freeChunks.TryDequeue(out var chunk)) return new LinkSendChunk(_segmentSize);
        Interlocked.Decrement(ref _freeChunkCount);
        return chunk;
    }

    public void Return(LinkSendChunk chunk)
    {
        if (Interlocked.Increment(ref _freeChunkCount) <= MaxFreeBytes / _segmentSize) _freeChunks.Enqueue(chunk);
        else Interlocked.Decrement(ref _freeChunkCount);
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
