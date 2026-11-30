using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Interception;

namespace Common.Networking.Link.Mux;

/// <summary>
/// One logical stream of a <see cref="LinkMuxConnection"/>. Reads come from what the connection's reader delivered;
/// a write hands the caller's memory to the connection's writer and completes once the writer has copied it out,
/// so the caller (a <see cref="LinkStream"/> pump) keeps its send accounting until the bytes have really left.
/// </summary>
/// <remarks>The write state is guarded by the owning connection's lock; at most one write is outstanding.</remarks>
[ExcludeFromInterception]
internal sealed class LinkMuxStream : Stream, IValueTaskSource
{
    /// <summary>The connection's reader stops reading the socket once this much waits here.</summary>
    private const i32 IncomingPauseThreshold = 1024 * 1024;

    private static readonly PipeOptions IncomingOptions = new(
        pauseWriterThreshold: IncomingPauseThreshold,
        resumeWriterThreshold: IncomingPauseThreshold / 2,
        minimumSegmentSize: 16 * 1024,
        useSynchronizationContext: false);

    private readonly LinkMuxConnection _owner;
    private readonly bool _canWrite;
    private ManualResetValueTaskSourceCore<bool> _write;

    internal LinkMuxStream(LinkMuxConnection owner, u32 channel, bool canRead, bool canWrite)
    {
        _owner = owner;
        _canWrite = canWrite;
        Channel = channel;
        Incoming = canRead ? new Pipe(IncomingOptions) : null;
    }

    internal u32 Channel { get; }

    /// <summary>Written only by the connection's reader, read only by <see cref="ReadAsync(Memory{byte},CancellationToken)"/>.</summary>
    internal Pipe? Incoming { get; }

    internal ReadOnlyMemory<u8> Pending { get; set; }
    internal bool WritePending { get; set; }
    internal bool EndRequested { get; set; }
    internal bool EndSent { get; set; }
    internal bool Queued { get; set; }
    internal bool Released { get; set; }

    /// <summary>Set by the connection's reader only.</summary>
    internal bool PeerEnded { get; set; }

    public override bool CanRead => Incoming is not null;
    public override bool CanWrite => _canWrite;
    public override bool CanSeek => false;

    public override ValueTask<i32> ReadAsync(Memory<u8> destination, CancellationToken token = default)
    {
        var reader = Incoming?.Reader ?? throw new NotSupportedException("This stream is write-only.");
        return reader.TryRead(out var result) ? new ValueTask<i32>(Consume(reader, result, destination.Span)) : ReadSlowAsync(reader, destination, token);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<i32> ReadSlowAsync(PipeReader reader, Memory<u8> destination, CancellationToken token)
    {
        var result = await reader.ReadAsync(token);
        return Consume(reader, result, destination.Span);
    }

    private static i32 Consume(PipeReader reader, ReadResult result, Span<u8> destination)
    {
        var buffer = result.Buffer;
        var count = (i32)Math.Min(buffer.Length, destination.Length);
        buffer.Slice(0, count).CopyTo(destination);
        reader.AdvanceTo(buffer.GetPosition(count));
        return count;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<u8> source, CancellationToken token = default)
    {
        if (!_canWrite) throw new NotSupportedException("This stream is read-only.");
        token.ThrowIfCancellationRequested();
        return source.IsEmpty ? default : _owner.QueueWrite(this, source);
    }

    /// <summary>Ends the write side: the peer reads to the end of what was written, then sees end of stream.</summary>
    public void CompleteWrites() => _owner.RequestEnd(this);

    internal short ResetWrite()
    {
        _write.Reset();
        return _write.Version;
    }

    internal void CompleteWrite(Exception? error)
    {
        if (error is null) _write.SetResult(true);
        else _write.SetException(error);
    }

    void IValueTaskSource.GetResult(short token) => _write.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _write.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags) => _write.OnCompleted(continuation, state, token, flags);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _owner.Release(this);
            Incoming?.Reader.Complete();
        }

        base.Dispose(disposing);
    }

    public override Task<i32> ReadAsync(u8[] buffer, i32 offset, i32 count, CancellationToken token)
        => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

    public override Task WriteAsync(u8[] buffer, i32 offset, i32 count, CancellationToken token)
        => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();

    public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;

    public override void Flush()
    {
    }

    public override i32 Read(u8[] buffer, i32 offset, i32 count) => throw new NotSupportedException("Use ReadAsync.");
    public override void Write(u8[] buffer, i32 offset, i32 count) => throw new NotSupportedException("Use WriteAsync.");
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override string ToString() => $"LinkMuxStream({Channel})";
}

[ExcludeFromInterception]
internal sealed class LinkMuxTransportStream(LinkMuxStream stream) : LinkTransportStream(stream, stream.Channel)
{
    public override void CompleteWrites() => stream.CompleteWrites();
}
