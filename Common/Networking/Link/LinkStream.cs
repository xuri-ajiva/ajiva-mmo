using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using Common.Networking.Rpc;
using Interception;
using Microsoft.Extensions.Logging;

namespace Common.Networking.Link;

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
/// One transport stream with pipes in front of it. Outbound data is written by callers and pumped to the transport
/// on a background task; inbound data is pumped from the transport into <see cref="Reader"/>.
/// </summary>
/// <remarks>
/// Writing never blocks: outbound data is queued without back-pressure and accounted in a
/// <see cref="LinkSendBuffer"/>; a peer that falls too far behind gets disconnected instead of stalling the caller.
/// Inbound data keeps back-pressure (the pump simply stops reading, which the transport's flow control passes on to the peer).
/// </remarks>
[ExcludeFromInterception]
public sealed class LinkStream : IRpcOutbound, IAsyncDisposable
{
    /// <summary>Inbound pipe back-pressure: the pump stops reading the transport once this much is waiting for dispatch.</summary>
    private const i32 InboundPauseThreshold = 1024 * 1024;

    /// <summary>
    /// Pipe segment size. Bigger segments allow bigger transport reads under load (fewer allocating
    /// ReadAsync calls) and fewer messages split across segments.
    /// </summary>
    private const i32 SegmentSize = 16 * 1024;

    /// <summary>
    /// Most queued bytes handed to the transport before they leave the pipe and <see cref="LinkSendBuffer"/>. A whole
    /// backlog at once would stay counted until its last byte is written, while the peer already answers its start.
    /// </summary>
    private const i32 MaxWriteBatch = 256 * 1024;

    /// <summary>
    /// Smallest free space a transport read is given. Deliberately much smaller than <see cref="SegmentSize"/>: a
    /// <c>GetMemory</c> hint larger than the space left starts a new segment, so a big hint would rent a fresh
    /// segment for every small read. ReadAsync returns as soon as any data is there, so this never delays a message.
    /// </summary>
    private const i32 MinReadSize = 512;

    private static readonly LinkSegmentPool Segments = new(SegmentSize);

    private static readonly PipeOptions InboundPipeOptions = new(
        pool: Segments,
        pauseWriterThreshold: InboundPauseThreshold,
        resumeWriterThreshold: InboundPauseThreshold / 2,
        minimumSegmentSize: SegmentSize,
        useSynchronizationContext: false);

    /// <summary>No pause threshold: FlushAsync always completes synchronously, so senders are never blocked.</summary>
    private static readonly PipeOptions OutboundPipeOptions = new(
        pool: Segments,
        readerScheduler: LinkSendScheduler.Instance,
        pauseWriterThreshold: 0,
        resumeWriterThreshold: 0,
        minimumSegmentSize: SegmentSize,
        useSynchronizationContext: false);

    private readonly LinkTransportStream _transport;
    private readonly ILogger _logger;
    private readonly Action<LinkStream, Exception?> _onTerminated;
    private readonly Action<LinkStream>? _onSendBufferFull;
    private readonly LinkSendBuffer _sendBuffer;
    private readonly i32 _maxPayloadBytes;
    private readonly CancellationToken _token;
    private readonly object _traceKey;
    private readonly LinkSendHold? _hold;
    private readonly Pipe? _outbound, _inbound;
    private readonly Lock _writeLock = new();
    private readonly Task _writerTask = Task.CompletedTask, _readerTask = Task.CompletedTask;
    private volatile bool _closed;

    /// <summary>Calls in the pipe that the pump doesn't know of yet. Guarded by the write lock.</summary>
    private bool _held;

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
    /// The connection this stream belongs to, which <see cref="RpcTraceContext.LimitConnections"/> counts; this
    /// stream alone if <c>null</c>.
    /// </param>
    /// <param name="hold">While it is active, calls wait for <see cref="SendHeld"/>. <c>null</c> to always send at once.</param>
    internal LinkStream(LinkTransportStream stream, ILogger logger, Action<LinkStream, Exception?> onTerminated,
        CancellationToken token, LinkSendBuffer? sendBuffer = null, Action<LinkStream>? onSendBufferFull = null,
        LinkChannelCounters? counters = null, i32 maxPayloadBytes = RpcLimits.DefaultMaxPayloadBytes,
        object? connection = null, LinkSendHold? hold = null)
    {
        _traceKey = connection ?? this;
        _hold = hold;
        Counters = counters;
        _transport = stream;
        _logger = logger;
        _onTerminated = onTerminated;
        _onSendBufferFull = onSendBufferFull;
        _sendBuffer = sendBuffer ?? new LinkSendBuffer(i64.MaxValue);
        _maxPayloadBytes = maxPayloadBytes;
        _token = token;

        if (stream.CanWrite)
        {
            _outbound = new Pipe(OutboundPipeOptions);
            _writerTask = Task.Run(PumpOutAsync, CancellationToken.None);
        }

        if (stream.CanRead)
        {
            _inbound = new Pipe(InboundPipeOptions);
            stream.ContinueReadsInline(); // PumpInAsync only copies
            _readerTask = Task.Run(PumpInAsync, CancellationToken.None);
        }
    }

    public i64 Id => _transport.Id;
    public bool IsClosed => _closed;
    internal LinkChannelCounters? Counters { get; }

    /// <summary>Inbound data. Only valid for streams that can read.</summary>
    public PipeReader Reader => _inbound?.Reader ?? throw new InvalidOperationException("Stream is write-only.");

    /// <summary>Completes when both pumps have stopped.</summary>
    public Task Completion => Task.WhenAll(_writerTask, _readerTask);

    /// <summary>
    /// Queues one framed call. Never blocks. Thread safe. Throws <see cref="RpcConnectionClosedException"/> when the
    /// stream is closed or when queuing it would exceed the send buffer limit (which also closes the stream). Carries
    /// <see cref="RpcTraceContext.Current"/>, if there is one and <see cref="RpcTraceContext.LimitConnections"/> lets it.
    /// </summary>
    public void WriteMessage(u16 methodId, scoped ref SerializedMessage message)
    {
        CheckCall(methodId, message.Length);
        var trace = RpcTraceContext.For(_traceKey);
        var frameBytes = FrameBytes(trace, (i64)message.Length);
        bool fits;
        using (_writeLock.EnterScope())
        {
            fits = TryReserve(frameBytes);
            if (fits)
            {
                try
                {
                    var writer = _outbound!.Writer;
                    WriteHeader(writer, methodId, trace, (i64)message.Length);
                    foreach (var memory in message) writer.Write(memory.Span);
                    FlushUnlessHeld(writer);
                }
                catch (Exception e)
                {
                    throw CloseAfterFailedWrite(frameBytes, e);
                }

                Counters?.Count(methodId, frameBytes);
            }
        }

        if (!fits) ThrowSendBufferFull();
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

        bool fits;
        using (_writeLock.EnterScope())
        {
            fits = TryReserve(bytes);
            if (fits)
            {
                try
                {
                    var writer = _outbound!.Writer;
                    foreach (ref readonly var call in calls)
                    {
                        WriteHeader(writer, call.MethodId, trace, call.Payload.Length);
                        writer.Write(call.Payload.Span);
                    }

                    FlushUnlessHeld(writer);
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
    }

    private void CheckCall(u16 methodId, u64 length)
    {
        if (_outbound is null) throw new InvalidOperationException("Stream is read-only.");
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

    private static void WriteHeader(PipeWriter writer, u16 methodId, RpcTraceContext? trace, i64 length)
    {
        if (trace is not { } context)
        {
            MessageHeader.Write(writer, (u8)methodId, MessageFlags.None, (u32)length);
            return;
        }

        MessageHeader.Write(writer, (u8)methodId, MessageFlags.TraceContext, (u32)(RpcTraceContext.Size + length));
        context.Write(writer.GetSpan(RpcTraceContext.Size));
        writer.Advance(RpcTraceContext.Size);
    }

    /// <summary>Call under the write lock.</summary>
    private void FlushUnlessHeld(PipeWriter writer)
    {
        if (_hold is { Active: true } hold)
        {
            _held = true;
            hold.AnyWaiting = true;
            // The hold may have ended meanwhile, without SendHeld seeing this call.
            Interlocked.MemoryBarrier();
            if (hold.Active) return;
        }

        _held = false;
        Flush(writer);
    }

    /// <summary>Sends the calls that were held. Call once the hold is no longer active, so that none is left behind.</summary>
    internal void SendHeld()
    {
        using var scope = _writeLock.EnterScope();
        if (!_held) return;
        _held = false;
        if (_closed) return; // CompleteWrites sends them, and a lost connection doesn't need them
        try
        {
            Flush(_outbound!.Writer);
        }
        catch (InvalidOperationException e)
        {
            _closed = true;
            _logger.LogDebug(e, "Stream {StreamId} ended before its held calls were sent", Id);
        }
    }

    /// <summary>Hands what was written to the pump, and throws if that has stopped.</summary>
    private static void Flush(PipeWriter writer)
    {
        // Without a pause threshold this completes synchronously; it only wakes the pump.
        var flush = writer.FlushAsync();
        if (!flush.IsCompleted)
            _ = flush.AsTask(); // not expected; observe it rather than leave the pipe's awaitable pending
        else if (flush.Result.IsCompleted)
            throw new InvalidOperationException("The pump has stopped.");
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
        if (_outbound is null) return;

        using var scope = _writeLock.EnterScope();
        if (_closed) return;
        _closed = true;
        _outbound.Writer.Complete();
    }

    /// <summary>Fails pending and future writes immediately, without flushing.</summary>
    internal void MarkClosed() => _closed = true;

    private void ThrowIfClosed()
    {
        if (_closed) throw new RpcConnectionClosedException($"Stream {Id} is closed.");
    }

    // Both pumps are one long-running async method each, so their state machine is allocated once per stream
    // (PipeReader.CopyToAsync / Stream.CopyToAsync allocate per awaited write/read). Transport reads and writes get
    // CancellationToken.None on purpose: a cancellable token makes QuicStream box its registration state on
    // every operation. They are unblocked by the connection closing or the stream being disposed instead;
    // _token is only used for the pipe side and to tell a shutdown from a failure. The outbound pipe is read once per
    // tick and player, so it is registered once for all reads there.

    private async Task PumpOutAsync()
    {
        Exception? error = null;
        var reader = _outbound!.Reader;
        var stream = _transport.Stream;
        await using var stop = _token.UnsafeRegister(static r => ((PipeReader)r!).CancelPendingRead(), reader);
        try
        {
            while (true)
            {
                var result = await reader.ReadAsync();
                if (_token.IsCancellationRequested)
                {
                    reader.AdvanceTo(result.Buffer.Start);
                    return;
                }

                var all = result.Buffer.Length <= MaxWriteBatch;
                var buffer = all ? result.Buffer : result.Buffer.Slice(0, MaxWriteBatch);
                // Read before AdvanceTo: afterwards the segments go back to the pipe's pool and Length is garbage.
                var length = buffer.Length;
                try
                {
                    foreach (var segment in buffer)
                        await stream.WriteAsync(segment, CancellationToken.None);
                }
                finally
                {
                    // QUIC sends from the caller's memory; only release it once every write completed.
                    reader.AdvanceTo(buffer.End);
                    _sendBuffer.Add(-length);
                }

                if (result.IsCanceled || (result.IsCompleted && all)) break;
            }

            _transport.CompleteWrites();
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
            _closed = true;
            await _outbound!.Reader.CompleteAsync(error);
        }

        if (error is not null && !_token.IsCancellationRequested)
            Notify(error);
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
        }

        if (!_token.IsCancellationRequested)
            Notify(error);
    }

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
        await Task.WhenAny(Completion, Task.Delay(TimeSpan.FromSeconds(2)));
    }

    public override string ToString() => $"LinkStream({Id})";
}
