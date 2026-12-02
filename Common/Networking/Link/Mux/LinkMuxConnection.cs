using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Common.Networking.Rpc;
using Interception;

namespace Common.Networking.Link.Mux;

/// <summary>
/// Gives a transport with a single ordered byte stream (TCP, WebSocket) the independent streams Link expects: a
/// bidirectional handshake stream plus unidirectional streams, interleaved as frames on the one byte stream.
/// </summary>
/// <remarks>
/// <para>
/// Frame: <c>[varint channel][varint length][payload]</c>. Channel 0 carries control messages, channel 1 is the
/// handshake stream, streams the client opens are odd (3, 5, ...) and the server's are even (2, 4, ...). A
/// zero-length frame ends a stream. The writer takes at most <see cref="MaxChunk"/> bytes from one stream before
/// moving to the next, so one large call doesn't hold up the other systems.
/// </para>
/// <para>
/// Control messages: <c>Close(i64 code)</c> replaces QUIC's CONNECTION_CLOSE, <c>Ping</c> is sent when nothing else
/// was sent for a third of the idle timeout. Receiving nothing for the idle timeout ends the connection. Unlike
/// QUIC, the byte stream can't skip queued data: a peer that stops reading never sees the Close frame that cuts
/// it off, and ends with a timeout instead.
/// </para>
/// </remarks>
[ExcludeFromInterception]
public sealed class LinkMuxConnection : ILinkTransportConnection
{
    private const u32 ControlChannel = 0;
    private const u32 HandshakeChannel = 1;
    private const i32 MaxChunk = 16 * 1024;
    private const i32 MaxFrameLength = 64 * 1024;
    private const i32 OutputBufferSize = 64 * 1024;
    private const i32 MaxHeaderLength = 10;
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
        Data,
        End,
        Close,
    }

    private readonly record struct Work(WorkKind Kind, LinkMuxStream? Stream = null, i32 Length = 0, i64 Code = 0);

    private readonly LinkDuplexStream _io;
    private readonly bool _isClient;
    private readonly TimeSpan _idleTimeout;
    private readonly Lock _lock = new();
    private readonly Dictionary<u32, LinkMuxStream> _streams = [];
    private readonly Queue<LinkMuxStream> _ready = new();
    private readonly Channel<LinkMuxStream> _accepted =
        Channel.CreateUnbounded<LinkMuxStream>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly TaskCompletionSource _closeSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly LinkMuxStream _handshake;
    private readonly u8[] _output = new u8[OutputBufferSize];
    private readonly Task _reader, _writer, _keepAlive;
    private i32 _outputLength;
    private u32 _nextChannel;
    private u32 _lastPeerChannel;
    private bool _pingRequested;
    private i64? _closeCode;
    private bool _closeWritten;
    private i64? _peerCloseCode;
    private LinkDisconnectInfo? _terminal;
    private i64 _lastReceived, _lastSent;
    private i32 _ioDisposed, _disposed;

    /// <param name="io">Owned by this connection from now on.</param>
    /// <param name="isClient">Which side opened the connection; decides who opens which channels.</param>
    public LinkMuxConnection(LinkDuplexStream io, bool isClient, TimeSpan idleTimeout)
    {
        _io = io;
        _isClient = isClient;
        _idleTimeout = idleTimeout;
        _nextChannel = isClient ? 3u : 2u;
        _lastPeerChannel = isClient ? 0u : 1u;
        _handshake = new LinkMuxStream(this, HandshakeChannel, canRead: true, canWrite: true);
        _streams[HandshakeChannel] = _handshake;
        _lastReceived = _lastSent = Stopwatch.GetTimestamp();

        _reader = Task.Run(ReadLoopAsync);
        _writer = Task.Run(WriteLoopAsync);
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

        Wake();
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
        await Task.WhenAll(_reader, _writer, _keepAlive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    #endregion

    #region Called by LinkMuxStream

    internal ValueTask QueueWrite(LinkMuxStream stream, ReadOnlyMemory<u8> data)
    {
        short version;
        lock (_lock)
        {
            ThrowIfEnded();
            if (stream.Released) throw new ObjectDisposedException(stream.ToString());
            if (stream.EndRequested) throw new InvalidOperationException($"{stream} was already completed.");
            if (stream.WritePending) throw new InvalidOperationException($"{stream} already has a write in progress.");

            version = stream.ResetWrite();
            stream.Pending = data;
            stream.WritePending = true;
            Enqueue(stream);
        }

        Wake();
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

        Wake();
    }

    internal void Release(LinkMuxStream stream)
    {
        bool failWrite;
        lock (_lock)
        {
            if (stream.Released) return;
            stream.Released = true;
            _streams.Remove(stream.Channel);
            failWrite = stream.WritePending;
            stream.WritePending = false;
        }

        if (failWrite)
            stream.CompleteWrite(new ObjectDisposedException(stream.ToString()));
    }

    #endregion

    #region Writer

    private async Task WriteLoopAsync()
    {
        try
        {
            while (true)
            {
                var work = TakeWork();
                switch (work.Kind)
                {
                    case WorkKind.None:
                        if (_outputLength > 0)
                            await FlushOutputAsync();
                        if (!await _wake.Reader.WaitToReadAsync()) return;
                        _wake.Reader.TryRead(out _);
                        break;
                    case WorkKind.Ping:
                        await WriteControlAsync(ControlKind.Ping, null);
                        break;
                    case WorkKind.Data:
                        await WriteFrameAsync(work.Stream!.Channel, work.Stream.Pending[..work.Length]);
                        AfterData(work.Stream, work.Length);
                        break;
                    case WorkKind.End:
                        await WriteFrameAsync(work.Stream!.Channel, ReadOnlyMemory<u8>.Empty);
                        break;
                    case WorkKind.Close:
                        await WriteControlAsync(ControlKind.Close, work.Code);
                        await FlushOutputAsync();
                        await _io.ShutdownSendAsync();
                        Volatile.Write(ref _closeWritten, true);
                        Terminate(new LinkDisconnectInfo(LinkDisconnectReason.LocalClose, work.Code));
                        return;
                }
            }
        }
        catch (Exception e)
        {
            Abort(Failure(e));
        }
    }

    private Work TakeWork()
    {
        lock (_lock)
        {
            if (_terminal is not null) return new Work(WorkKind.None);
            if (_pingRequested)
            {
                _pingRequested = false;
                return new Work(WorkKind.Ping);
            }

            while (_ready.TryDequeue(out var stream))
            {
                stream.Queued = false;
                if (stream.Released) continue;
                if (stream.WritePending)
                    return new Work(WorkKind.Data, stream, Math.Min(stream.Pending.Length, MaxChunk));
                if (stream.EndRequested && !stream.EndSent)
                {
                    stream.EndSent = true;
                    return new Work(WorkKind.End, stream);
                }
            }

            return _closeCode is { } code ? new Work(WorkKind.Close, Code: code) : new Work(WorkKind.None);
        }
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

            if (stream.WritePending || stream is { EndRequested: true, EndSent: false })
                Enqueue(stream); // to the back: the other streams get their turn first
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

    private void Wake() => _wake.Writer.TryWrite(true);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteFrameAsync(u32 channel, ReadOnlyMemory<u8> payload)
    {
        if (OutputBufferSize - _outputLength < MaxHeaderLength + payload.Length)
            await FlushOutputAsync();

        var span = _output.AsSpan(_outputLength);
        var header = WriteVarU32(span, channel);
        header += WriteVarU32(span[header..], (u32)payload.Length);
        payload.Span.CopyTo(span[header..]);
        _outputLength += header + payload.Length;
        Volatile.Write(ref _lastSent, Stopwatch.GetTimestamp());
    }

    private ValueTask WriteControlAsync(ControlKind kind, i64? code)
    {
        var payload = new u8[code is null ? 1 : 9];
        payload[0] = (u8)kind;
        if (code is { } value)
            BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(1), value);
        return WriteFrameAsync(ControlChannel, payload);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FlushOutputAsync()
    {
        await _io.Stream.WriteAsync(_output.AsMemory(0, _outputLength));
        _outputLength = 0;
    }

    #endregion

    #region Reader

    private async Task ReadLoopAsync()
    {
        var reader = PipeReader.Create(_io.Stream,
            new StreamPipeReaderOptions(bufferSize: 64 * 1024, minimumReadSize: 4 * 1024, leaveOpen: true));
        var end = new LinkDisconnectInfo(LinkDisconnectReason.LocalClose);
        try
        {
            while (true)
            {
                var result = await reader.ReadAsync();
                Volatile.Write(ref _lastReceived, Stopwatch.GetTimestamp());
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
                    await incoming.Writer.CompleteAsync();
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
            return;
        }

        foreach (var segment in payload)
            incoming.Writer.Write(segment.Span);
        await incoming.Writer.FlushAsync(); // back-pressure: waits while the stream's reader is behind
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
        using var timer = new PeriodicTimer(interval > TimeSpan.FromMilliseconds(50) ? interval : TimeSpan.FromMilliseconds(50));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                var now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastReceived), now) > _idleTimeout)
                {
                    Abort(new LinkDisconnectInfo(LinkDisconnectReason.Timeout, null,
                        new TimeoutException($"Nothing received for {_idleTimeout}.")));
                    return;
                }

                if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastSent), now) < interval) continue;
                lock (_lock)
                    _pingRequested = true;
                Wake();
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
        List<LinkMuxStream>? failed = null;
        lock (_lock)
        {
            if (_terminal is not null) return;
            _terminal = info;
            foreach (var stream in _streams.Values)
            {
                if (!stream.WritePending) continue;
                stream.WritePending = false;
                (failed ??= []).Add(stream);
            }
        }

        _wake.Writer.TryComplete();
        _accepted.Writer.TryComplete();
        _closeSent.TrySetResult();
        _stop.Cancel();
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
