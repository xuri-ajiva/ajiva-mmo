using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Engine.Common.Core.Networking.Rpc;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Link.Mux;

/// <summary>
/// Gives a transport with a single ordered byte stream (TCP, WebSocket) the independent streams Link expects: a
/// bidirectional handshake stream plus unidirectional streams, interleaved as frames on the one byte stream.
/// </summary>
/// <remarks>
/// <para>
/// Frame: <c>[varint channel][varint length][payload]</c>. Channel 0 carries control messages, channel 1 is the
/// handshake stream, streams the client opens are odd (3, 5, ...) and the server's are even (2, 4, ...). A
/// zero-length frame ends a stream. Small calls of all streams share chunks. A call that needs more than one goes to a
/// queue of its stream; the writer takes one chunk at a time, in turn from the shared ones and from each such stream,
/// so one large call doesn't hold up the other systems.
/// </para>
/// <para>
/// Control messages: <c>Close(i64 code)</c> replaces QUIC's CONNECTION_CLOSE, <c>Ping</c> is sent when nothing else
/// was sent for a third of the idle timeout. Receiving nothing for the idle timeout ends the connection. Unlike
/// QUIC, the byte stream can't skip queued data: a peer that stops reading never sees the Close frame that cuts
/// it off, and ends with a timeout instead.
/// </para>
/// </remarks>
[ExcludeFromInterception]
public sealed class LinkMuxConnection : ILinkTransportConnection, IThreadPoolWorkItem
{
    private const u32 ControlChannel = 0;
    private const u32 HandshakeChannel = 1;
    private const i32 MaxFrameLength = 64 * 1024;
    internal const i32 MaxHeaderLength = 10;
    private static readonly TimeSpan GracefulCloseTimeout = TimeSpan.FromSeconds(2);

    private enum ControlKind : u8
    {
        Close = 1,
        Ping = 2,
    }

    private enum WorkKind
    {
        None,
        Ping,
        Chunk,
        Data,
        End,
        Close,
    }

    private readonly record struct Work(WorkKind Kind, LinkMuxStream? Stream = null, LinkSendChunk? Chunk = null, i64 Code = 0);

    private readonly LinkDuplexStream _io;
    private readonly bool _isClient;
    private readonly TimeSpan _idleTimeout;
    private readonly i64 _idleTimeoutMs;
    private readonly Lock _lock = new();
    private readonly Dictionary<u32, LinkMuxStream> _streams = [];

    /// <summary>Those with work of their own, in the order of their turns.</summary>
    private readonly Queue<LinkMuxStream> _ready = new();
    private readonly Channel<LinkMuxStream> _accepted =
        Channel.CreateUnbounded<LinkMuxStream>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _closeSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly LinkMuxStream _handshake;
    private readonly u8[] _controlScratch = new u8[32];
    private readonly Task _reader, _keepAlive;

    // Guarded by _lock.

    /// <summary>Small calls of all streams.</summary>
    private readonly LinkChunkQueue _shared = new();

    /// <summary>How many chunks <see cref="_shared"/> has had taken from it. They are numbered from 1.</summary>
    private i64 _sharedTaken;

    /// <summary>The last chunk was a shared one, so a stream's own is next.</summary>
    private bool _ownTurn;

    private bool _writerActive;
    private TaskCompletionSource? _writerIdle;

    private u32 _nextChannel;
    private u32 _lastPeerChannel;
    private bool _pingRequested;
    private i64? _closeCode;
    private bool _closeWritten;
    private i64? _peerCloseCode;
    private LinkDisconnectInfo? _terminal;
    private i64 _lastReceivedMs, _lastSentMs;
    private i32 _ioDisposed, _disposed;

    /// <param name="io">Owned by this connection from now on.</param>
    /// <param name="isClient">Which side opened the connection; decides who opens which channels.</param>
    public LinkMuxConnection(LinkDuplexStream io, bool isClient, TimeSpan idleTimeout)
    {
        _io = io;
        _isClient = isClient;
        _idleTimeout = idleTimeout;
        _idleTimeoutMs = Math.Max(1, (i64)idleTimeout.TotalMilliseconds);
        _nextChannel = isClient ? 3u : 2u;
        _lastPeerChannel = isClient ? 0u : 1u;
        _handshake = new LinkMuxStream(this, HandshakeChannel, canRead: true, canWrite: true);
        _streams[HandshakeChannel] = _handshake;
        _lastReceivedMs = _lastSentMs = Environment.TickCount64;

        _reader = Task.Run(ReadLoopAsync);
        _keepAlive = Task.Run(KeepAliveLoopAsync);
    }

    public IPEndPoint? RemoteEndPoint => _io.RemoteEndPoint;
    public IPEndPoint? LocalEndPoint => _io.LocalEndPoint;

    #region ILinkTransportConnection

    public ValueTask<LinkTransportStream> OpenControlStreamAsync(CancellationToken token)
        => _isClient
            ? ValueTask.FromResult<LinkTransportStream>(new LinkMuxTransportStream(_handshake))
            : throw new InvalidOperationException("The server accepts the control stream; the client opens it.");

    public ValueTask<LinkTransportStream> AcceptControlStreamAsync(CancellationToken token)
        => _isClient
            ? throw new InvalidOperationException("The client opens the control stream; the server accepts it.")
            : ValueTask.FromResult<LinkTransportStream>(new LinkMuxTransportStream(_handshake));

    public ValueTask<LinkTransportStream> OpenOutboundStreamAsync(CancellationToken token)
    {
        LinkMuxStream stream;
        lock (_lock)
        {
            ThrowIfEnded();
            stream = new LinkMuxStream(this, _nextChannel, canRead: false, canWrite: true);
            _streams.Add(stream.Channel, stream);
            _nextChannel += 2;
        }

        return ValueTask.FromResult<LinkTransportStream>(new LinkMuxTransportStream(stream));
    }

    public async ValueTask<LinkTransportStream> AcceptInboundStreamAsync(CancellationToken token)
    {
        try
        {
            return new LinkMuxTransportStream(await _accepted.Reader.ReadAsync(token));
        }
        catch (ChannelClosedException)
        {
            throw Ended();
        }
    }

    /// <summary>Sends everything already queued, then <c>Close(errorCode)</c>, then shuts down the write side.</summary>
    public async ValueTask CloseAsync(i64 errorCode, CancellationToken token)
    {
        lock (_lock)
        {
            if (_terminal is null && _closeCode is null)
                _closeCode = errorCode;
        }

        ScheduleSend();
        await _closeSent.Task.WaitAsync(token);
    }

    public LinkDisconnectInfo Classify(Exception exception) => exception switch
    {
        LinkTransportClosedException closed => closed.Info,
        IOException or SocketException or ObjectDisposedException =>
            new LinkDisconnectInfo(LinkDisconnectReason.TransportError, null, exception),
        _ => LinkDisconnectInfo.From(exception),
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // After our Close, let the peer finish reading and close its side, so closing the socket doesn't reset
        // the connection while the peer still has data to read.
        if (Volatile.Read(ref _closeWritten))
            await _reader.WaitAsync(GracefulCloseTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Terminate(new LinkDisconnectInfo(LinkDisconnectReason.LocalClose));
        await DisposeIoAsync();

        Task? waitWriter;
        lock (_lock)
            waitWriter = _writerActive ? (_writerIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task : null;

        await Task.WhenAll(_reader, _keepAlive, waitWriter ?? Task.CompletedTask)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    #endregion

    #region Called by LinkStream

    /// <summary>
    /// Starts writing calls of <paramref name="stream"/> that take <paramref name="bytes"/> together. The writer holds
    /// the connection's lock until it is disposed. Call <see cref="ScheduleSend"/> or <see cref="SendQueued"/> afterwards.
    /// </summary>
    internal LinkChunkWriter StartWriting(LinkMuxStream stream, LinkSendBuffer sendBuffer, i64 bytes)
    {
        var scope = _lock.EnterScope();
        try
        {
            ThrowIfEnded();
            ThrowIfFinished(stream);
            if (bytes > LinkChunkWriter.MaxInOne || !stream.Own.IsEmpty)
            {
                Enqueue(stream);
                return new LinkChunkWriter(stream.Own, sendBuffer, stream.Channel, scope);
            }

            // Here and not after writing: the chunk may be a new one.
            var room = HeaderLength(stream.Channel, (i32)bytes) + (i32)bytes;
            _shared.WithRoom(room, sendBuffer);
            stream.LastShared = _sharedTaken + _shared.Count;
            return new LinkChunkWriter(_shared, sendBuffer, stream.Channel, scope);
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    #endregion

    #region Called by LinkMuxStream

    internal ValueTask QueueWrite(LinkMuxStream stream, ReadOnlyMemory<u8> data)
    {
        short version;
        lock (_lock)
        {
            ThrowIfEnded();
            ThrowIfFinished(stream);
            if (stream.WritePending) throw new InvalidOperationException($"{stream} already has a write in progress.");

            version = stream.ResetWrite();
            stream.Pending = data;
            stream.WritePending = true;
            Enqueue(stream);
        }

        ScheduleSend();
        return new ValueTask(stream, version);
    }

    internal void RequestEnd(LinkMuxStream stream)
    {
        lock (_lock)
        {
            if (stream.EndRequested || stream.Released || _terminal is not null) return;
            stream.EndRequested = true;
            Enqueue(stream);
        }

        ScheduleSend();
    }

    private static void ThrowIfFinished(LinkMuxStream stream)
    {
        if (stream.Released) throw new ObjectDisposedException(stream.ToString());
        if (stream.EndRequested) throw new InvalidOperationException($"{stream} was already completed.");
    }

    internal void Release(LinkMuxStream stream)
    {
        bool failWrite;
        LinkSendChunk? unsent;
        lock (_lock)
        {
            if (stream.Released) return;
            stream.Released = true;
            _streams.Remove(stream.Channel);
            failWrite = stream.WritePending;
            stream.WritePending = false;
            unsent = stream.Own.TakeAll();
        }

        unsent?.ReleaseAll();
        stream.SetWritesDone();
        if (failWrite)
            stream.CompleteWrite(new ObjectDisposedException(stream.ToString()));
    }

    #endregion

    #region Writer

    /// <summary>Has a thread pool thread send what waits.</summary>
    internal void ScheduleSend()
    {
        if (TryStartSending()) ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    /// <summary>
    /// Hands what waits to the transport on this thread, as far as it takes it at once. The rest follows by itself.
    /// </summary>
    internal void SendQueued()
    {
        if (TryStartSending()) _ = SendAsync();
    }

    void IThreadPoolWorkItem.Execute() => _ = SendAsync();

    private bool TryStartSending()
    {
        lock (_lock)
        {
            if (_writerActive || _terminal is not null) return false;
            if (_shared.IsEmpty && _ready.Count == 0 && !_pingRequested && _closeCode is null) return false;
            return _writerActive = true;
        }
    }

    /// <summary>Never throws: a failure ends the connection.</summary>
    private async Task SendAsync()
    {
        try
        {
            while (true)
            {
                var work = TakeWork();
                switch (work.Kind)
                {
                    case WorkKind.None:
                        return;
                    case WorkKind.Ping:
                        await WriteAsync(_controlScratch.AsMemory(0, FormatControlFrame(_controlScratch, ControlKind.Ping, null)));
                        break;
                    case WorkKind.Chunk:
                        try
                        {
                            await WriteAsync(work.Chunk!.Written);
                        }
                        finally
                        {
                            work.Chunk!.Release();
                        }

                        break;
                    case WorkKind.Data:
                        await WriteDataAsync(work.Stream!);
                        break;
                    case WorkKind.End:
                        await WriteAsync(_controlScratch.AsMemory(0, WriteHeader(_controlScratch, work.Stream!.Channel, 0)));
                        work.Stream!.SetWritesDone();
                        break;
                    case WorkKind.Close:
                        await WriteAsync(_controlScratch.AsMemory(0,
                            FormatControlFrame(_controlScratch, ControlKind.Close, work.Code)));
                        await _io.ShutdownSendAsync();
                        Volatile.Write(ref _closeWritten, true);
                        Terminate(new LinkDisconnectInfo(LinkDisconnectReason.LocalClose, work.Code));
                        break; // the next round ends the writer
                }
            }
        }
        catch (Exception e)
        {
            Abort(Failure(e));
            TaskCompletionSource? idle;
            lock (_lock) idle = StopWriterLocked();
            idle?.TrySetResult();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteAsync(ReadOnlyMemory<u8> bytes)
    {
        await _io.Stream.WriteAsync(bytes);
        Volatile.Write(ref _lastSentMs, Environment.TickCount64);
    }

    /// <summary>One frame of what the stream's caller waits to have written.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteDataAsync(LinkMuxStream stream)
    {
        var length = i32.Min(stream.Pending.Length, LinkChunkWriter.MaxInOne);
        var chunk = LinkSegmentPool.Shared.RentChunk();
        try
        {
            chunk.Length = WriteHeader(chunk.Free, stream.Channel, length);
            stream.Pending.Span[..length].CopyTo(chunk.Free);
            chunk.Length += length;
            await WriteAsync(chunk.Written);
        }
        finally
        {
            chunk.Release();
        }

        AfterData(stream, length);
    }

    private TaskCompletionSource? StopWriterLocked()
    {
        _writerActive = false;
        var idle = _writerIdle;
        _writerIdle = null;
        return idle;
    }

    /// <summary>What the writer does next. Without any, it has stopped.</summary>
    private Work TakeWork()
    {
        TaskCompletionSource? idle;
        lock (_lock)
        {
            if (_terminal is null)
            {
                if (_pingRequested)
                {
                    _pingRequested = false;
                    return new Work(WorkKind.Ping);
                }

                var own = NextWithOwnWork();
                // A stream's own work never passes what it has in the shared chunks.
                if (!_shared.IsEmpty && (own is null || !_ownTurn || own.LastShared > _sharedTaken))
                {
                    _ownTurn = true;
                    _sharedTaken++;
                    return new Work(WorkKind.Chunk, Chunk: _shared.Take());
                }

                if (own is not null)
                {
                    _ownTurn = false;
                    return TakeOwnWork(own);
                }

                if (_closeCode is { } code) return new Work(WorkKind.Close, Code: code);
            }

            idle = StopWriterLocked();
        }

        idle?.TrySetResult();
        return new Work(WorkKind.None);
    }

    private LinkMuxStream? NextWithOwnWork()
    {
        while (_ready.TryPeek(out var stream))
        {
            if (stream is { Released: false, HasOwnWork: true }) return stream;
            stream.Queued = false;
            _ready.Dequeue();
        }

        return null;
    }

    /// <param name="stream">The first of <see cref="_ready"/>. Goes to the back, so that the others get their turn first.</param>
    private Work TakeOwnWork(LinkMuxStream stream)
    {
        _ready.Dequeue();
        stream.Queued = false;
        if (stream.Own.Take() is { } chunk)
        {
            if (stream.HasOwnWork) Enqueue(stream);
            return new Work(WorkKind.Chunk, Chunk: chunk);
        }

        if (stream.WritePending) return new Work(WorkKind.Data, stream); // AfterData queues it again
        stream.EndSent = true;
        return new Work(WorkKind.End, stream);
    }

    private void AfterData(LinkMuxStream stream, i32 written)
    {
        var completed = false;
        lock (_lock)
        {
            if (!stream.WritePending) return;
            stream.Pending = stream.Pending[written..];
            if (stream.Pending.IsEmpty)
            {
                stream.WritePending = false;
                completed = true;
            }

            if (stream.HasOwnWork) Enqueue(stream);
        }

        if (completed)
            stream.CompleteWrite(null);
    }

    private void Enqueue(LinkMuxStream stream)
    {
        if (stream.Queued) return;
        stream.Queued = true;
        _ready.Enqueue(stream);
    }

    private static i32 FormatControlFrame(Span<u8> dst, ControlKind kind, i64? code)
    {
        var payloadLen = code is null ? 1 : 9;
        var pos = WriteHeader(dst, ControlChannel, payloadLen);
        dst[pos++] = (u8)kind;
        if (code is { } value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(dst[pos..], value);
            pos += 8;
        }

        return pos;
    }

    #endregion

    #region Reader

    private async Task ReadLoopAsync()
    {
        var reader = PipeReader.Create(_io.Stream,
            new StreamPipeReaderOptions(pool: LinkSegmentPool.Shared, bufferSize: LinkSegmentPool.DefaultSegmentSize,
                minimumReadSize: 4 * 1024, leaveOpen: true));
        var end = new LinkDisconnectInfo(LinkDisconnectReason.LocalClose);
        try
        {
            while (true)
            {
                var result = await reader.ReadAsync();
                Volatile.Write(ref _lastReceivedMs, Environment.TickCount64);
                var buffer = result.Buffer;
                i64 leftover;
                try
                {
                    while (TryReadFrame(ref buffer, out var channel, out var payload))
                        await HandleFrameAsync(channel, payload);
                    leftover = buffer.Length;
                }
                finally
                {
                    reader.AdvanceTo(buffer.Start, buffer.End);
                }

                if (!result.IsCompleted) continue;
                if (leftover > 0)
                    throw new RpcProtocolException("The connection ended in the middle of a frame.");

                end = _peerCloseCode is { } code
                    ? new LinkDisconnectInfo(LinkDisconnectReason.RemoteClose, code)
                    : new LinkDisconnectInfo(LinkDisconnectReason.TransportError, null,
                        new IOException("The peer closed the connection without a Close frame."));
                return;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            end = _terminal ?? new LinkDisconnectInfo(LinkDisconnectReason.LocalClose);
        }
        catch (Exception e)
        {
            end = Failure(e);
        }
        finally
        {
            await reader.CompleteAsync();
            Terminate(end);
            foreach (var stream in SnapshotStreams())
            {
                if (stream.Incoming is { } incoming)
                {
                    await incoming.Writer.CompleteAsync();
                    stream.OnDataAvailable?.Invoke();
                }
            }
        }
    }

    private static bool TryReadFrame(ref ReadOnlySequence<u8> buffer, out u32 channel, out ReadOnlySequence<u8> payload)
    {
        var reader = new SequenceReader<u8>(buffer);
        payload = default;
        if (!TryReadVarU32(ref reader, out channel) || !TryReadVarU32(ref reader, out var length))
            return false;
        if (length > MaxFrameLength)
            throw new RpcProtocolException($"Peer sent a {length} byte frame; the limit is {MaxFrameLength}.");
        if (reader.Remaining < length)
            return false;

        payload = reader.UnreadSequence.Slice(0, length);
        buffer = buffer.Slice(payload.End);
        return true;
    }

    private async ValueTask HandleFrameAsync(u32 channel, ReadOnlySequence<u8> payload)
    {
        if (channel == ControlChannel)
        {
            HandleControl(payload);
            return;
        }

        var stream = FindOrAccept(channel);
        if (stream is null) return; // a stream this side already released

        var incoming = stream.Incoming ??
                       throw new RpcProtocolException($"Peer wrote to channel {channel}, which only this side writes.");
        if (stream.PeerEnded)
            throw new RpcProtocolException($"Peer wrote to channel {channel} after ending it.");

        if (payload.IsEmpty)
        {
            stream.PeerEnded = true;
            await incoming.Writer.CompleteAsync();
            stream.OnDataAvailable?.Invoke();
            return;
        }

        foreach (var segment in payload)
            incoming.Writer.Write(segment.Span);
        await incoming.Writer.FlushAsync(_stop.Token); // back-pressure: waits while the stream's reader is behind
        stream.OnDataAvailable?.Invoke();
    }

    private void HandleControl(ReadOnlySequence<u8> payload)
    {
        if (payload.IsEmpty) throw new RpcProtocolException("Empty control frame.");
        Span<u8> bytes = stackalloc u8[9];
        var length = (i32)Math.Min(payload.Length, bytes.Length);
        payload.Slice(0, length).CopyTo(bytes);

        switch ((ControlKind)bytes[0])
        {
            case ControlKind.Close when length == 9:
                _peerCloseCode = BinaryPrimitives.ReadInt64LittleEndian(bytes[1..]);
                break;
            case ControlKind.Close:
                throw new RpcProtocolException("Malformed Close frame.");
            case ControlKind.Ping:
                break; // receiving anything already counts as a sign of life
            default:
                break; // unknown control messages are ignored so newer peers can add some
        }
    }

    private LinkMuxStream? FindOrAccept(u32 channel)
    {
        lock (_lock)
        {
            if (_streams.TryGetValue(channel, out var stream)) return stream;

            var peerOwned = channel % 2 == (_isClient ? 0u : 1u);
            if (!peerOwned || channel <= _lastPeerChannel) return null;
            if (_terminal is not null) return null;

            stream = new LinkMuxStream(this, channel, canRead: true, canWrite: false);
            _streams.Add(channel, stream);
            _lastPeerChannel = channel;
            _accepted.Writer.TryWrite(stream);
            return stream;
        }
    }

    #endregion

    #region Lifetime

    private async Task KeepAliveLoopAsync()
    {
        var interval = _idleTimeout / 3;
        var intervalMs = Math.Max(50, (i64)interval.TotalMilliseconds);
        using var timer = new PeriodicTimer(interval > TimeSpan.FromMilliseconds(50) ? interval : TimeSpan.FromMilliseconds(50));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                var now = Environment.TickCount64;
                if (now - Volatile.Read(ref _lastReceivedMs) > _idleTimeoutMs)
                {
                    Abort(new LinkDisconnectInfo(LinkDisconnectReason.Timeout, null,
                        new TimeoutException($"Nothing received for {_idleTimeout}.")));
                    return;
                }

                if (now - Volatile.Read(ref _lastSentMs) < intervalMs) continue;
                lock (_lock)
                    _pingRequested = true;
                ScheduleSend();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private LinkDisconnectInfo Failure(Exception exception)
    {
        if (exception is RpcProtocolException)
            return new LinkDisconnectInfo(LinkDisconnectReason.ProtocolError, LinkCodes.ProtocolError, exception);
        if (Volatile.Read(ref _ioDisposed) != 0)
            return new LinkDisconnectInfo(LinkDisconnectReason.LocalClose, null, exception);
        return Classify(exception);
    }

    /// <summary>Ends the connection with <paramref name="info"/> (the first reason wins) and fails pending work.</summary>
    private void Terminate(LinkDisconnectInfo info)
    {
        LinkMuxStream[] streams;
        List<LinkMuxStream>? failed = null;
        List<LinkSendChunk?> unsent;
        lock (_lock)
        {
            if (_terminal is not null) return;
            _terminal = info;
            streams = [.. _streams.Values];
            unsent = [_shared.TakeAll()];
            foreach (var stream in streams)
            {
                unsent.Add(stream.Own.TakeAll());
                if (!stream.WritePending) continue;
                stream.WritePending = false;
                (failed ??= []).Add(stream);
            }
        }

        foreach (var chunks in unsent) chunks?.ReleaseAll();
        _accepted.Writer.TryComplete();
        _closeSent.TrySetResult();
        _stop.Cancel();
        foreach (var stream in streams)
            stream.SetWritesDone();
        foreach (var stream in failed ?? [])
            stream.CompleteWrite(new LinkTransportClosedException(info));
    }

    /// <summary>Ends the connection and closes the socket right away, which also stops the reader.</summary>
    private void Abort(LinkDisconnectInfo info)
    {
        Terminate(info);
        _ = DisposeIoAsync();
    }

    private async Task DisposeIoAsync()
    {
        if (Interlocked.Exchange(ref _ioDisposed, 1) != 0) return;
        try
        {
            await _io.DisposeAsync();
        }
#pragma warning disable ERP022 // The connection is gone either way; the reason was recorded by Terminate.
        catch (Exception)
        {
        }
#pragma warning restore ERP022
    }

    private void ThrowIfEnded()
    {
        if (_terminal is not null || _closeCode is not null) throw Ended();
    }

    private LinkTransportClosedException Ended()
        => new(_terminal ?? new LinkDisconnectInfo(LinkDisconnectReason.LocalClose, _closeCode));

    private LinkMuxStream[] SnapshotStreams()
    {
        lock (_lock)
            return [.. _streams.Values];
    }

    #endregion

    /// <summary>How long <see cref="WriteHeader"/> gets.</summary>
    internal static i32 HeaderLength(u32 channel, i32 length) => VarU32Length(channel) + VarU32Length((u32)length);

    /// <summary>Returns how many bytes it wrote.</summary>
    internal static i32 WriteHeader(Span<u8> destination, u32 channel, i32 length)
    {
        var written = WriteVarU32(destination, channel);
        return written + WriteVarU32(destination[written..], (u32)length);
    }

    private static i32 VarU32Length(u32 value)
    {
        var len = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            len++;
        }

        return len;
    }

    private static i32 WriteVarU32(Span<u8> destination, u32 value)
    {
        var i = 0;
        while (value >= 0x80)
        {
            destination[i++] = (u8)(value | 0x80);
            value >>= 7;
        }

        destination[i++] = (u8)value;
        return i;
    }

    private static bool TryReadVarU32(ref SequenceReader<u8> reader, out u32 value)
    {
        value = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            if (!reader.TryRead(out var b)) return false;
            value |= (u32)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
        }

        throw new RpcProtocolException("Malformed varint in frame header.");
    }

    public override string ToString() => $"LinkMuxConnection({RemoteEndPoint})";
}
