using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Link.Mux;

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
        pool: LinkSegmentPool.Shared,
        pauseWriterThreshold: IncomingPauseThreshold,
        resumeWriterThreshold: IncomingPauseThreshold / 2,
        minimumSegmentSize: LinkSegmentPool.DefaultSegmentSize,
        useSynchronizationContext: false);

    private readonly LinkMuxConnection _owner;
    private readonly bool _canWrite;
    private ManualResetValueTaskSourceCore<bool> _write;
    private readonly TaskCompletionSource _writesDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private const i32 Idle = 0, Reading = 1, Disposed = 2;

    /// <summary>Whether a read is in progress, so <see cref="Dispose"/> knows who may complete the pipe's reader.</summary>
    private i32 _readState;

    /// <summary>See <see cref="TakeDirectReader"/>.</summary>
    private bool _readerTaken;

    internal LinkMuxStream(LinkMuxConnection owner, u32 channel, bool canRead, bool canWrite)
    {
        _owner = owner;
        _canWrite = canWrite;
        Channel = channel;
        Incoming = canRead ? new Pipe(IncomingOptions) : null;
    }

    internal LinkMuxConnection Owner => _owner;
    internal u32 Channel { get; }

    /// <summary>Written only by the connection's reader, read only by <see cref="ReadAsync(Memory{byte},CancellationToken)"/> or direct reader.</summary>
    internal Pipe? Incoming { get; }

    /// <summary>Called by the connection's reader right after flushing bytes to <see cref="Incoming"/>.</summary>
    internal Action? OnDataAvailable { get; set; }

    internal ReadOnlyMemory<u8> Pending { get; set; }
    internal bool WritePending { get; set; }

    /// <summary>
    /// Calls that don't share chunks with other streams: big ones, and small ones that come while a big one waits. The
    /// connection's writer takes one chunk at a time from each stream that has some.
    /// </summary>
    internal LinkChunkQueue Own { get; } = new();

    /// <summary>The number of the last shared chunk that has something of this stream, which its own work comes after.</summary>
    internal i64 LastShared { get; set; }

    internal bool EndRequested { get; set; }
    internal bool EndSent { get; set; }
    internal bool Queued { get; set; }
    internal bool Released { get; set; }
    internal bool HasOwnWork => !Own.IsEmpty || WritePending || (EndRequested && !EndSent);

    /// <summary>Completes when the end was sent, or never will be.</summary>
    internal Task WritesDone => _writesDone.Task;
    internal void SetWritesDone() => _writesDone.TrySetResult();

    /// <summary>Set by the connection's reader only.</summary>
    internal bool PeerEnded { get; set; }

    public override bool CanRead => Incoming is not null;
    public override bool CanWrite => _canWrite;
    public override bool CanSeek => false;

    /// <summary>See <see cref="LinkTransportStream.TakeDirectReader"/>. Whoever takes it also completes it.</summary>
    internal PipeReader? TakeDirectReader(Action onDataAvailable)
    {
        if (Incoming is null) return null;
        OnDataAvailable = onDataAvailable;
        _readerTaken = true;
        return Incoming.Reader;
    }

    public override ValueTask<i32> ReadAsync(Memory<u8> destination, CancellationToken token = default)
    {
        var reader = Incoming?.Reader ?? throw new NotSupportedException("This stream is write-only.");
        switch (Interlocked.CompareExchange(ref _readState, Reading, Idle))
        {
            case Disposed:
                return ValueTask.FromException<i32>(new ObjectDisposedException(ToString()));
            case Reading:
                return ValueTask.FromException<i32>(new InvalidOperationException($"{this} already has a read in progress."));
        }

        if (!reader.TryRead(out var result))
            return ReadSlowAsync(reader, destination, token);

        try
        {
            return new ValueTask<i32>(Consume(reader, result, destination.Span));
        }
        catch (Exception e)
        {
            return ValueTask.FromException<i32>(e);
        }
        finally
        {
            EndRead(reader);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<i32> ReadSlowAsync(PipeReader reader, Memory<u8> destination, CancellationToken token)
    {
        try
        {
            var result = await reader.ReadAsync(token);
            return Consume(reader, result, destination.Span);
        }
        finally
        {
            EndRead(reader);
        }
    }

    private i32 Consume(PipeReader reader, ReadResult result, Span<u8> destination)
    {
        var buffer = result.Buffer;
        if (result.IsCanceled)
        {
            // Only Dispose cancels the read; the data that was waiting is dropped with the stream.
            reader.AdvanceTo(buffer.Start);
            throw new ObjectDisposedException(ToString());
        }

        var count = (i32)Math.Min(buffer.Length, destination.Length);
        buffer.Slice(0, count).CopyTo(destination);
        reader.AdvanceTo(buffer.GetPosition(count));
        return count;
    }

    /// <summary>Completes the pipe's reader if <see cref="Dispose"/> came while this read was in progress.</summary>
    private void EndRead(PipeReader reader)
    {
        if (Interlocked.CompareExchange(ref _readState, Idle, Reading) == Disposed)
            reader.Complete();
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
            if (Incoming is { } incoming)
            {
                if (_readerTaken)
                {
                    incoming.Reader.CancelPendingRead();
                }
                else
                {
                    // A read in progress holds the pipe's buffer: completing the reader under it would hand those
                    // segments back while they are copied. Wake it instead; it completes the reader when it returns.
                    switch (Interlocked.Exchange(ref _readState, Disposed))
                    {
                        case Idle:
                            incoming.Reader.Complete();
                            break;
                        case Reading:
                            incoming.Reader.CancelPendingRead();
                            break;
                    }
                }
            }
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
    internal LinkMuxStream MuxStream => stream;

    internal override PipeReader? TakeDirectReader(Action onDataAvailable) => stream.TakeDirectReader(onDataAvailable);

    public override void CompleteWrites() => stream.CompleteWrites();
}
