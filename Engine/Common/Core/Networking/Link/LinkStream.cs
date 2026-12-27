using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Engine.Common.Core.Networking.Link.Mux;
using Engine.Common.Core.Networking.Rpc;
using Engine.Interception;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Networking.Link;

/// <summary>
/// Outbound bytes that callers have queued but the transport has not taken yet, shared by the outbound streams of one
/// connection, or owned by one stream whose system has its own budget. Grows when the peer reads slower than this
/// side sends.
/// </summary>
[ExcludeFromInterception]
public sealed class LinkSendBuffer(i64 limit)
{
    private i64 _buffered;

    /// <summary>Queuing more than this closes the connection with <see cref="LinkCodes.SendBufferFull"/>.</summary>
    public i64 Limit { get; } = limit;

    public i64 Buffered => Volatile.Read(ref _buffered);

    internal i64 Add(i64 bytes) => Interlocked.Add(ref _buffered, bytes);
}

/// <summary>
/// One transport stream. Callers write their calls into chunks that wait here, or in the connection if that is a
/// multiplexed one, until a worker hands them to the transport. What arrives is read from <see cref="Reader"/>.
/// </summary>
/// <remarks>
/// Writing never blocks: outbound data is queued without back-pressure and accounted in a
/// <see cref="LinkSendBuffer"/>; a peer that falls too far behind gets disconnected instead of stalling the caller.
/// Inbound data keeps back-pressure (the pump simply stops reading, which the transport's flow control passes on to the peer).
/// </remarks>
[ExcludeFromInterception]
public sealed class LinkStream : IRpcOutbound, IThreadPoolWorkItem, IAsyncDisposable
{
    /// <summary>Inbound pipe back-pressure: the pump stops reading the transport once this much is waiting for dispatch.</summary>
    private const i32 InboundPauseThreshold = 1024 * 1024;

    /// <summary>
    /// Smallest free space a transport read is given. Deliberately much smaller than a segment: a
    /// <c>GetMemory</c> hint larger than the space left starts a new segment, so a big hint would rent a fresh
    /// segment for every small read. ReadAsync returns as soon as any data is there, so this never delays a message.
    /// </summary>
    private const i32 MinReadSize = 512;

    private static readonly PipeOptions InboundPipeOptions = new(
        pool: LinkSegmentPool.Shared,
        pauseWriterThreshold: InboundPauseThreshold,
        resumeWriterThreshold: InboundPauseThreshold / 2,
        minimumSegmentSize: LinkSegmentPool.DefaultSegmentSize,
        useSynchronizationContext: false);

    private readonly LinkTransportStream _transport;
    private readonly LinkMuxStream? _muxStream;
    private readonly LinkConnection? _connection;
    private readonly ILogger _logger;
    private readonly Action<LinkStream, Exception?> _onTerminated;
    private readonly Action<LinkStream>? _onSendBufferFull;
    private readonly Action? _onInboundData;
    private readonly LinkSendBuffer _sendBuffer;
    private readonly i32 _maxPayloadBytes;
    private readonly CancellationToken _token;
    private readonly object _traceKey;
    private readonly Pipe? _inbound;
    private readonly PipeReader? _directReader;
    private readonly Lock _writeLock = new();
    private readonly Task _readerTask = Task.CompletedTask;

    // Only for transports with streams of their own; a multiplexed connection does this for all of its streams.
    // Guarded by the write lock, except that _inFlight and _pendingWrite belong to whoever set _sending.

    /// <summary>What no worker has taken yet.</summary>
    private readonly LinkChunkQueue _queue = new();
    private bool _sending, _completing, _writesEnded;
    private LinkSendChunk _inFlight = null!;
    private ValueTaskAwaiter _pendingWrite;
    private readonly Action _afterWrite;
    private readonly TaskCompletionSource _writesDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile bool _closed;
    private i32 _disposed;

    /// <param name="onTerminated">
    /// Called once per direction when the transport ends: with <c>null</c> when the peer finished the stream
    /// cleanly, otherwise with the failure. Not called for shutdowns caused by <paramref name="token"/>.
    /// </param>
    /// <param name="sendBuffer">Budget for queued outbound data, usually shared by all streams of a connection.</param>
    /// <param name="onSendBufferFull">
    /// Called (outside any lock, on the sending thread) when a write would exceed <paramref name="sendBuffer"/>.
    /// The write is rejected and the stream is closed; the owner is expected to close the connection.
    /// </param>
    /// <param name="counters">Counts every message written, under the write lock.</param>
    /// <param name="maxPayloadBytes">Largest payload <see cref="WriteMessage"/> accepts, the system's limit.</param>
    /// <param name="connection">
    /// The connection this stream belongs to, which <see cref="RpcTraceContext.LimitConnections"/> counts and which
    /// may hold its calls back; this stream alone if <c>null</c>.
    /// </param>
    /// <param name="onInboundData">Called on a network thread when <see cref="Reader"/> has something new or ends.</param>
    internal LinkStream(LinkTransportStream stream, ILogger logger, Action<LinkStream, Exception?> onTerminated,
        CancellationToken token, LinkSendBuffer? sendBuffer = null, Action<LinkStream>? onSendBufferFull = null,
        LinkChannelCounters? counters = null, i32 maxPayloadBytes = RpcLimits.DefaultMaxPayloadBytes,
        LinkConnection? connection = null, Action? onInboundData = null)
    {
        _traceKey = (object?)connection ?? this;
        _connection = connection;
        Counters = counters;
        _transport = stream;
        _logger = logger;
        _onTerminated = onTerminated;
        _onSendBufferFull = onSendBufferFull;
        _onInboundData = onInboundData;
        _sendBuffer = sendBuffer ?? new LinkSendBuffer(i64.MaxValue);
        _maxPayloadBytes = maxPayloadBytes;
        _token = token;
        _afterWrite = AfterWrite;

        if (!stream.CanWrite) _writesDone.SetResult();
        else if (stream is LinkMuxTransportStream mux) _muxStream = mux.MuxStream;

        if (stream.CanRead)
        {
            if (stream.TakeDirectReader(NotifyInboundData) is { } direct)
            {
                _directReader = direct;
            }
            else
            {
                _inbound = new Pipe(InboundPipeOptions);
                _readerTask = Task.Run(PumpInAsync, CancellationToken.None);
            }
        }
    }

    public i64 Id => _transport.Id;
    public bool IsClosed => _closed;
    internal LinkChannelCounters? Counters { get; }

    /// <summary>Inbound data. Only valid for streams that can read.</summary>
    public PipeReader Reader => _directReader ?? _inbound?.Reader ?? throw new InvalidOperationException("Stream is write-only.");

    /// <summary>Completes when nothing more is sent or received.</summary>
    public Task Completion => Task.WhenAll(_muxStream?.WritesDone ?? _writesDone.Task, _readerTask);

    /// <summary>
    /// Queues one framed call. Never blocks. Thread safe. Throws <see cref="RpcConnectionClosedException"/> when the
    /// stream is closed or when queuing it would exceed the send buffer limit (which also closes the stream). Carries
    /// <see cref="RpcTraceContext.Current"/>, if there is one and <see cref="RpcTraceContext.LimitConnections"/> lets it.
    /// </summary>
    public void WriteMessage(u16 methodId, scoped ref SerializedMessage message)
    {
        CheckCall(methodId, message.Length);
        var trace = RpcTraceContext.For(_traceKey);
        var bytes = FrameBytes(trace, (i64)message.Length);
        bool fits, full = false;
        using (_writeLock.EnterScope())
        {
            fits = TryReserve(bytes);
            if (fits)
            {
                try
                {
                    using var writer = StartWriting(bytes);
                    writer.Start(bytes);
                    WriteHeader(writer, methodId, trace, (i32)message.Length);
                    foreach (var memory in message) writer.Write(memory.Span);
                    full = writer.HasFullChunk;
                }
                catch (Exception e)
                {
                    throw CloseAfterFailedWrite(bytes, e);
                }

                Counters?.Count(methodId, bytes);
            }
        }

        if (!fits) ThrowSendBufferFull();
        SendOrHold(full);
    }

    /// <inheritdoc/>
    /// <remarks>Throws and traces like <see cref="WriteMessage"/>.</remarks>
    public void WriteMessages(ReadOnlySpan<RpcCall> calls)
    {
        if (calls.IsEmpty) return;
        var trace = RpcTraceContext.For(_traceKey);
        var bytes = 0L;
        foreach (ref readonly var call in calls)
        {
            CheckCall(call.MethodId, (u64)call.Payload.Length);
            bytes += FrameBytes(trace, call.Payload.Length);
        }

        bool fits, full = false;
        using (_writeLock.EnterScope())
        {
            fits = TryReserve(bytes);
            if (fits)
            {
                try
                {
                    using var writer = StartWriting(bytes);
                    var together = bytes <= LinkChunkWriter.MaxInOne;
                    if (together) writer.Start(bytes);
                    foreach (ref readonly var call in calls)
                    {
                        if (!together) writer.Start(FrameBytes(trace, call.Payload.Length));
                        WriteHeader(writer, call.MethodId, trace, call.Payload.Length);
                        writer.Write(call.Payload.Span);
                    }

                    full = writer.HasFullChunk;
                }
                catch (Exception e)
                {
                    throw CloseAfterFailedWrite(bytes, e);
                }

                if (Counters is { } counters)
                {
                    foreach (ref readonly var call in calls)
                        counters.Count(call.MethodId, FrameBytes(trace, call.Payload.Length));
                }
            }
        }

        if (!fits) ThrowSendBufferFull();
        SendOrHold(full);
    }

    private void CheckCall(u16 methodId, u64 length)
    {
        if (!_transport.CanWrite) throw new InvalidOperationException("Stream is read-only.");
        if (methodId is 0 or > u8.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(methodId), methodId, "Method ids are 1 to 255 on the wire.");
        if (length > (u64)_maxPayloadBytes)
            throw new RpcException($"RPC payload of {length} bytes exceeds the {_maxPayloadBytes} byte limit.");
    }

    private static i64 FrameBytes(RpcTraceContext? trace, i64 length) =>
        MessageHeader.Size + (trace is null ? 0 : RpcTraceContext.Size) + length;

    /// <summary>Counts bytes into the send buffer. If they don't fit, the stream is closed. Call under the write lock.</summary>
    private bool TryReserve(i64 bytes)
    {
        ThrowIfClosed();
        if (_sendBuffer.Add(bytes) <= _sendBuffer.Limit) return true;
        _sendBuffer.Add(-bytes);
        _closed = true;
        return false;
    }

    /// <summary>Call under the write lock.</summary>
    private LinkChunkWriter StartWriting(i64 bytes) => _muxStream is { } mux
        ? mux.Owner.StartWriting(mux, _sendBuffer, bytes)
        : new LinkChunkWriter(_queue, _sendBuffer);

    private static void WriteHeader(scoped in LinkChunkWriter writer, u16 methodId, RpcTraceContext? trace, i32 payloadLength)
    {
        Span<u8> header = stackalloc u8[MessageHeader.Size + RpcTraceContext.Size];
        var fields = trace is null ? 0 : RpcTraceContext.Size;
        header[0] = (u8)methodId;
        header[1] = (u8)(trace is null ? MessageFlags.None : MessageFlags.TraceContext);
        BinaryPrimitives.WriteUInt32LittleEndian(header[2..], (u32)(fields + payloadLength));
        trace?.Write(header[MessageHeader.Size..]);
        writer.Write(header[..(MessageHeader.Size + fields)]);
    }

    /// <summary>Call outside the write lock, after writing.</summary>
    /// <param name="full">There is enough for a send of its own, so it goes out even in a tick.</param>
    private void SendOrHold(bool full)
    {
        if (!full && _connection?.Hold() == true) return;
        if (_muxStream is { } mux) mux.Owner.ScheduleSend();
        else if (TryStartSending()) ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    private RpcConnectionClosedException CloseAfterFailedWrite(i64 reserved, Exception e)
    {
        _sendBuffer.Add(-reserved);
        _closed = true;
        return new RpcConnectionClosedException($"Stream {Id} was closed while sending.", e);
    }

    /// <summary>Call outside the write lock: the handler closes the connection.</summary>
    [DoesNotReturn]
    private void ThrowSendBufferFull()
    {
        try
        {
            _onSendBufferFull?.Invoke(this);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error while handling a full send buffer on stream {StreamId}", Id);
        }

        throw new RpcConnectionClosedException(
            $"Send buffer limit of {_sendBuffer.Limit} bytes exceeded on stream {Id}: the peer is not reading fast enough. The connection is being closed.");
    }

    /// <summary>Stops accepting writes; already buffered data is still sent, then the stream is finished.</summary>
    public void CompleteWrites()
    {
        if (!_transport.CanWrite) return;
        using (_writeLock.EnterScope())
        {
            if (_closed) return;
            _closed = true;
            _completing = true;
        }

        if (_muxStream is not null) _muxStream.CompleteWrites();
        else if (TryStartSending()) ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    /// <summary>Fails pending and future writes immediately, without flushing.</summary>
    internal void MarkClosed()
    {
        _closed = true;
        if (_muxStream is not null) return;
        using (_writeLock.EnterScope())
        {
            if (_sending) return; // that ends once its write returns, as the connection is closing
        }

        EndWrites();
    }

    private void ThrowIfClosed()
    {
        if (_closed) throw new RpcConnectionClosedException($"Stream {Id} is closed.");
    }

    /// <summary>
    /// Hands what waits to the transport on this thread, as far as it takes it at once. The rest follows by itself.
    /// </summary>
    internal void SendQueued()
    {
        if (TryStartSending()) Send();
    }

    void IThreadPoolWorkItem.Execute() => Send();

    private bool TryStartSending()
    {
        using var scope = _writeLock.EnterScope();
        if (_sending || _writesEnded || (_queue.IsEmpty && !_completing)) return false;
        return _sending = true;
    }

    // Not an async method: this runs for every player in every tick, and one that waits would allocate.
    private void Send()
    {
        try
        {
            while (TakeChunk())
            {
                // No cancellation: a cancellable token makes QuicStream box its registration state on every write. The
                // connection closing or the stream being disposed ends it instead.
                ValueTaskAwaiter write;
                try
                {
                    write = _transport.Stream.WriteAsync(_inFlight.Written, CancellationToken.None).GetAwaiter();
                }
                catch
                {
                    _inFlight.Release();
                    throw;
                }

                if (!write.IsCompleted)
                {
                    _pendingWrite = write;
                    write.UnsafeOnCompleted(_afterWrite);
                    return;
                }

                EndWrite(write);
            }
        }
        catch (Exception e)
        {
            FailWrites(e);
        }
    }

    private void AfterWrite()
    {
        try
        {
            EndWrite(_pendingWrite);
        }
        catch (Exception e)
        {
            FailWrites(e);
            return;
        }

        Send();
    }

    private void EndWrite(ValueTaskAwaiter write)
    {
        try
        {
            write.GetResult();
        }
        finally
        {
            _inFlight.Release(); // QUIC sends from this memory
        }
    }

    /// <summary>Sets the next chunk in flight. Without one, sending is over until something is queued, or for good.</summary>
    private bool TakeChunk()
    {
        bool complete;
        var cancelled = _token.IsCancellationRequested;
        using (_writeLock.EnterScope())
        {
            if (!cancelled && _queue.Take() is { } chunk)
            {
                _inFlight = chunk;
                return true;
            }

            complete = _completing && !cancelled;
            if (!complete && !cancelled)
            {
                _sending = false;
                return false;
            }
        }

        if (complete) _transport.CompleteWrites();
        EndWrites();
        return false;
    }

    private void FailWrites(Exception error)
    {
        EndWrites();
        if (!_token.IsCancellationRequested) Notify(error);
    }

    /// <summary>Nothing is sent any more.</summary>
    private void EndWrites()
    {
        LinkSendChunk? dropped;
        using (_writeLock.EnterScope())
        {
            _closed = true;
            _writesEnded = true;
            _sending = false;
            dropped = _queue.TakeAll();
        }

        dropped?.ReleaseAll();
        _writesDone.TrySetResult();
    }

    private async Task PumpInAsync()
    {
        Exception? error = null;
        var writer = _inbound!.Writer;
        var stream = _transport.Stream;
        try
        {
            while (true)
            {
                var memory = writer.GetMemory(MinReadSize);
                var read = await stream.ReadAsync(memory, CancellationToken.None);
                if (read == 0) break; // peer finished the stream

                writer.Advance(read);
                var flush = await writer.FlushAsync(_token);
                NotifyInboundData();
                if (flush.IsCompleted || flush.IsCanceled) break;
            }
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            error = e;
        }
        finally
        {
            // Complete cleanly even on failure so the reader can still dispatch what already arrived;
            // the failure itself is reported through the termination callback.
            await _inbound!.Writer.CompleteAsync();
            NotifyInboundData();
        }

        if (!_token.IsCancellationRequested)
            Notify(error);
    }

    private void NotifyInboundData() => _onInboundData?.Invoke();

    private void Notify(Exception? error)
    {
        try
        {
            _onTerminated(this, error);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error while handling termination of stream {StreamId}", Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closed = true;
        try
        {
            await _transport.DisposeAsync();
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error disposing stream {StreamId}", Id);
        }

        // Disposing the transport stream unblocks the pumps; don't wait forever if it doesn't.
        var completion = Completion;
        if (!completion.IsCompleted)
            await Task.WhenAny(completion, Task.Delay(TimeSpan.FromSeconds(2)));
        MarkClosed();
    }

    public override string ToString() => $"LinkStream({Id})";
}
