using Interception;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using Common.Networking.Rpc;
using Common.Rpc;
using Microsoft.Extensions.Logging;

namespace Common.Networking.AjivaQuic;

/// <summary>
/// RPC side of one QUIC connection: runs the handshake, opens one unidirectional stream per system the peer
/// implements, accepts the peer's streams, dispatches incoming calls and tracks the connection's lifetime.
/// </summary>
/// <remarks>
/// The connection ends exactly once; <see cref="Closed"/> then fires with the reason. Owners must still call
/// <see cref="DisposeAsync"/> (or <see cref="CloseAsync"/>) to release the QUIC resources.
/// </remarks>
[ExcludeFromInterception]
public sealed class QConnectionStreamHandler : IStreamHandler, IAsyncDisposable
{
    public static TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Most outbound data one connection may have queued (sent by callers, not yet taken by QUIC). Sending past it
    /// closes the connection with <see cref="QCloseCodes.SendBufferFull"/> instead of blocking the caller. The default
    /// fits one maximum-size payload with room to spare; lower it on servers with many connections. Read when a
    /// connection is created.
    /// </summary>
    public static i64 SendBufferLimit { get; set; } = 2L * RpcLimits.MaxPayloadBytes;

    /// <summary>Queued outbound data above which <see cref="QClientBase.IsSendCongested"/> reports true.</summary>
    public static i64 SendCongestionThreshold { get; set; } = 1024 * 1024;
    private static readonly TimeSpan StreamBindTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan GracefulCloseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Messages up to this size are dispatched straight from the pipe; bigger ones are accumulated.</summary>
    private const i32 InlineThreshold = 256 * 1024;

    private readonly RpcSystemRegistry _registry;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly QSendBuffer _sendBuffer = new(SendBufferLimit);
    private readonly ConcurrentDictionary<Type, QStream> _outbound = new();
    private readonly ConcurrentDictionary<i64, InboundChannel> _inbound = new();
    private readonly ConcurrentBag<Task> _tasks = [];
    private readonly TaskCompletionSource<QDisconnectInfo> _closed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Lock _modeLock = new();
    private readonly Lock _closeLock = new();
    private PollMode _mode;
    private IRpcContext? _continuousContext;
    private bool _warnedPollWhileContinuous;

    private QuicConnection? _connection;
    private QuicStream? _controlStream;
    private IReadOnlyDictionary<u32, SystemMappings> _mappings = new Dictionary<u32, SystemMappings>();
    private bool _isClient;
    private i32 _closeStarted;
    private volatile bool _discardInbound;
    private QDisconnectInfo? _disconnectInfo;
    private Task? _closeTask;

    private enum PollMode
    {
        None,
        Manual,
        Continuous,
    }

    public QConnectionStreamHandler(RpcSystemRegistry registry, ILogger logger)
    {
        _registry = registry;
        _logger = logger;
    }

    /// <summary>Raised once, on a thread-pool thread, when the connection ends for any reason.</summary>
    public event Action<QDisconnectInfo>? Closed;

    public bool IsClosed => Volatile.Read(ref _closeStarted) != 0;

    /// <summary>Outbound bytes queued on this connection that QUIC has not taken yet.</summary>
    public i64 SendBufferedBytes => _sendBuffer.Buffered;
    public QDisconnectInfo? DisconnectInfo => _disconnectInfo;

    /// <summary>Completes with the disconnect reason when the connection ends.</summary>
    public Task<QDisconnectInfo> Completion => _closed.Task;

    public IReadOnlyCollection<SystemMappings> Mappings => _mappings.Values.ToArray();
    public IPEndPoint? RemoteEndPoint => _connection?.RemoteEndPoint;
    public IPEndPoint? LocalEndPoint => _connection?.LocalEndPoint;

    #region Setup

    public async Task InitAsync(QuicConnection connection, bool isClient, CancellationToken token)
    {
        if (_connection is not null) throw new InvalidOperationException("Handler is already initialized.");
        _connection = connection;
        _isClient = isClient;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        timeout.CancelAfter(HandshakeTimeout);
        try
        {
            List<SystemMappings> mappings;
            if (isClient)
            {
                _controlStream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, timeout.Token);
                mappings = await RpcHandshake.OfferAsync(_controlStream, _registry, timeout.Token);
            }
            else
            {
                _controlStream = await connection.AcceptInboundStreamAsync(timeout.Token);
                if (_controlStream.Type != QuicStreamType.Bidirectional)
                    throw new RpcProtocolException("The first stream must be the bidirectional RPC control stream.");
                mappings = await RpcHandshake.AcceptAsync(_controlStream, _registry, _logger, timeout.Token);
            }

            _mappings = mappings.ToDictionary(m => m.Id);
            _logger.LogInformation("RPC handshake with {Remote} done, {Count} systems negotiated: {Systems}",
                connection.RemoteEndPoint, mappings.Count, string.Join(", ", mappings.Select(m => $"{m.SystemHash} [{m.Flags}]")));

            Track(AcceptLoopAsync());
            await OpenOutboundStreamsAsync(timeout.Token);
        }
        catch (OperationCanceledException e) when (timeout.IsCancellationRequested && !token.IsCancellationRequested &&
                                                   !_lifetime.IsCancellationRequested)
        {
            throw new TimeoutException($"RPC handshake did not complete within {HandshakeTimeout}.", e);
        }
    }

    private async Task OpenOutboundStreamsAsync(CancellationToken token)
    {
        var peerImplements = _isClient ? RpcSystemSideFlags.ServerHasImple : RpcSystemSideFlags.ClientHasImple;
        var header = new u8[4];
        foreach (var mapping in _mappings.Values)
        {
            if (!mapping.Flags.HasFlag(peerImplements)) continue;
            if (!_registry.TryGetProxy(mapping.SystemHash, out var descriptor)) continue;

            var quicStream = await _connection!.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, token);
            BinaryPrimitives.WriteUInt32LittleEndian(header, mapping.Id);
            await quicStream.WriteAsync(header, token);

            _outbound[descriptor.SystemType] = new QStream(quicStream, _logger, OnStreamTerminated, _lifetime.Token,
                _sendBuffer, OnSendBufferFull);
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            QuicStream quicStream;
            try
            {
                quicStream = await _connection!.AcceptInboundStreamAsync(_lifetime.Token);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // This is where a peer close, idle timeout or network loss shows up first.
                BeginClose(QDisconnectInfo.From(e));
                return;
            }

            Track(BindInboundStreamAsync(quicStream));
        }
    }

    private async Task BindInboundStreamAsync(QuicStream quicStream)
    {
        try
        {
            if (quicStream.Type != QuicStreamType.Unidirectional)
                throw new RpcProtocolException("Peer opened an unexpected bidirectional stream.");

            var header = new u8[4];
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
            {
                timeout.CancelAfter(StreamBindTimeout);
                try
                {
                    await quicStream.ReadExactlyAsync(header, timeout.Token);
                }
                catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
                {
                    throw new RpcProtocolException($"Peer did not identify stream {quicStream.Id} within {StreamBindTimeout}.");
                }
                catch (EndOfStreamException e)
                {
                    throw new RpcProtocolException($"Peer closed stream {quicStream.Id} before identifying it.", e);
                }
            }

            var id = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (!_mappings.TryGetValue(id, out var mapping))
                throw new RpcProtocolException($"Peer opened a stream for unknown system id {id}.");

            var weImplement = _isClient ? RpcSystemSideFlags.ClientHasImple : RpcSystemSideFlags.ServerHasImple;
            if (!mapping.Flags.HasFlag(weImplement) ||
                !_registry.TryGetImplementation(mapping.SystemHash, out var implementation))
                throw new RpcProtocolException($"Peer opened a stream for '{mapping.SystemHash}', which this side does not implement.");

            var stream = new QStream(quicStream, _logger, OnStreamTerminated, _lifetime.Token);
            var channel = new InboundChannel(stream, implementation, id);
            lock (_modeLock)
            {
                if (IsClosed)
                {
                    channel.Ended = true;
                }
                else
                {
                    if (_inbound.Values.Any(c => c.MappingId == id) || !_inbound.TryAdd(stream.Id, channel))
                        throw new RpcProtocolException($"Peer opened a second stream for '{mapping.SystemHash}'.");
                    if (_mode == PollMode.Continuous)
                        StartChannelLoop(channel, _continuousContext!);
                }
            }

            if (channel.Ended)
                await stream.DisposeAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            await DisposeQuietly(quicStream);
        }
        catch (Exception e)
        {
            await DisposeQuietly(quicStream);
            if (!IsClosed)
                Fail(QDisconnectInfo.From(e));
        }
    }

    #endregion

    #region IStreamHandler

    public QStream GetStreamFor<T>() where T : IRpcSystem
    {
        if (IsClosed)
            throw new RpcConnectionClosedException($"Connection to {RemoteEndPoint} is closed ({_disconnectInfo}).",
                _disconnectInfo?.Exception);
        if (_outbound.TryGetValue(typeof(T), out var stream))
            return stream;
        if (_connection is null)
            throw new RpcConnectionClosedException("Connection is not established yet.");

        throw new RpcSystemNotAvailableException(
            $"RPC system '{typeof(T).Name}' is not available on this connection: the peer does not implement it, or it is not registered as a proxy on this side.");
    }

    public void Poll(IRpcContext context)
    {
        lock (_modeLock)
        {
            if (_mode == PollMode.Continuous)
            {
                if (!_warnedPollWhileContinuous)
                {
                    _warnedPollWhileContinuous = true;
                    _logger.LogWarning("Poll() ignored: connection {Remote} already dispatches continuously", RemoteEndPoint);
                }

                return;
            }

            _mode = PollMode.Manual;
            foreach (var channel in _inbound.Values)
                PollChannel(channel, context);
        }
    }

    public void PollContinuously(IRpcContext context)
    {
        lock (_modeLock)
        {
            if (_mode == PollMode.Continuous) return;
            _mode = PollMode.Continuous;
            _continuousContext = context;
            foreach (var channel in _inbound.Values)
                StartChannelLoop(channel, context);
        }
    }

    #endregion

    #region Inbound dispatch

    private void PollChannel(InboundChannel channel, IRpcContext context)
    {
        if (channel.Ended) return;
        var reader = channel.Stream.Reader;
        try
        {
            while (reader.TryRead(out var result))
            {
                var buffer = result.Buffer;
                var before = buffer.Length;
                try
                {
                    if (_discardInbound) buffer = buffer.Slice(buffer.End);
                    else ProcessBuffer(channel, ref buffer, context);
                }
                finally
                {
                    reader.AdvanceTo(buffer.Start, buffer.End);
                }

                if (result.IsCompleted)
                {
                    EndChannel(channel, buffer.Length);
                    return;
                }

                if (buffer.Length == before) return; // waiting for more data
            }
        }
        catch (Exception e)
        {
            EndChannel(channel, 0);
            Fail(QDisconnectInfo.From(e));
        }
    }

    private void StartChannelLoop(InboundChannel channel, IRpcContext context)
        => Track(Task.Run(() => RunChannelAsync(channel, context)));

    private async Task RunChannelAsync(InboundChannel channel, IRpcContext context)
    {
        var reader = channel.Stream.Reader;
        try
        {
            while (true)
            {
                // No cancellation token: the pipe completes when the stream ends or the connection closes,
                // and whatever arrived before that is still dispatched.
                var result = await reader.ReadAsync();
                var buffer = result.Buffer;
                try
                {
                    if (_discardInbound) buffer = buffer.Slice(buffer.End);
                    else ProcessBuffer(channel, ref buffer, context);
                }
                finally
                {
                    reader.AdvanceTo(buffer.Start, buffer.End);
                }

                if (result.IsCompleted)
                {
                    EndChannel(channel, buffer.Length);
                    return;
                }
            }
        }
        catch (Exception e)
        {
            EndChannel(channel, 0);
            if (!IsClosed)
                Fail(QDisconnectInfo.From(e));
        }
    }

    private void EndChannel(InboundChannel channel, i64 leftoverBytes)
    {
        if (channel.Ended) return;
        channel.Ended = true;
        if ((leftoverBytes > 0 || channel.HasPartial) && !IsClosed)
            _logger.LogWarning("Stream {StreamId} for {System} ended in the middle of a message", channel.Stream.Id,
                channel.Descriptor.SystemType.Name);
        channel.ReleasePartial();
        channel.Stream.Reader.Complete();

        // The peer finished its stream: it is shutting down. The connection close normally follows right away;
        // if it doesn't, close our side after a grace period.
        if (!IsClosed)
            Track(CloseAfterGraceAsync());
    }

    private async Task CloseAfterGraceAsync()
    {
        try
        {
            await Task.Delay(GracefulCloseTimeout, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        BeginClose(new QDisconnectInfo(QDisconnectReason.RemoteClose, QCloseCodes.Normal));
    }

    /// <summary>Dispatches every complete message in <paramref name="buffer"/> and slices off what was consumed.</summary>
    private void ProcessBuffer(InboundChannel channel, ref ReadOnlySequence<u8> buffer, IRpcContext context)
    {
        while (true)
        {
            if (channel.Partial is { } partial)
            {
                var take = (i32)Math.Min(channel.PartialLength - channel.PartialFilled, buffer.Length);
                buffer.Slice(0, take).CopyTo(partial.AsSpan(channel.PartialFilled));
                channel.PartialFilled += take;
                buffer = buffer.Slice(take);
                if (channel.PartialFilled < channel.PartialLength) return;

                try
                {
                    Dispatch(channel, context, channel.PartialMethod, partial.AsSpan(0, channel.PartialLength));
                }
                finally
                {
                    channel.ReleasePartial();
                }

                continue;
            }

            if (!MessageHeader.TryRead(buffer, out var header)) return;
            if (header.PayloadLength > RpcLimits.MaxPayloadBytes)
                throw new RpcProtocolException(
                    $"Peer sent a {header.PayloadLength} byte message for {channel.Descriptor.SystemType.Name}; the limit is {RpcLimits.MaxPayloadBytes}.");

            var length = (i32)header.PayloadLength;
            var total = MessageHeader.Size + length;
            if (buffer.Length >= total)
            {
                var payload = buffer.Slice(MessageHeader.Size, length);
                if (payload.IsSingleSegment)
                {
                    Dispatch(channel, context, header.MethodId, payload.FirstSpan);
                }
                else
                {
                    var rented = ArrayPool<u8>.Shared.Rent(length);
                    try
                    {
                        payload.CopyTo(rented);
                        Dispatch(channel, context, header.MethodId, rented.AsSpan(0, length));
                    }
                    finally
                    {
                        ArrayPool<u8>.Shared.Return(rented);
                    }
                }

                buffer = buffer.Slice(total);
                continue;
            }

            if (length > InlineThreshold)
            {
                // Too big to wait for in the pipe (it would hit back-pressure); collect it piece by piece.
                channel.BeginPartial(header.MethodId, length);
                buffer = buffer.Slice(MessageHeader.Size);
                continue;
            }

            return;
        }
    }

    private void Dispatch(InboundChannel channel, IRpcContext context, u16 methodId, ReadOnlySpan<u8> payload)
    {
        try
        {
            channel.Descriptor.Dispatch(channel.Implementation, context, methodId, payload);
        }
        catch (RpcProtocolException)
        {
            throw;
        }
        catch (RpcConnectionClosedException e)
        {
            // The handler tried to call back while this (or the target) connection was going away.
            _logger.LogDebug(e, "RPC call {Method} on {System} could not call back: connection closed",
                channel.Descriptor.MethodIdToString(methodId), channel.Descriptor.SystemType.Name);
        }
        catch (Exception e)
        {
            // A throwing handler must not take the connection down; framing is intact, so carry on.
            _logger.LogError(e, "RPC call {Method} on {System} from {Remote} threw",
                channel.Descriptor.MethodIdToString(methodId), channel.Descriptor.SystemType.Name, RemoteEndPoint);
        }
    }

    #endregion

    #region Lifetime

    private void OnStreamTerminated(QStream stream, Exception? error)
    {
        // A clean end of an inbound stream is handled by its channel; failures end the connection.
        if (error is not null && !IsClosed)
            BeginClose(QDisconnectInfo.From(error));
    }

    private void OnSendBufferFull(QStream stream)
    {
        if (IsClosed) return;
        Fail(new QDisconnectInfo(QDisconnectReason.SendBufferFull, QCloseCodes.SendBufferFull));
    }

    private void Fail(QDisconnectInfo info)
    {
        BeginClose(info);
        var code = info.Reason switch
        {
            QDisconnectReason.ProtocolError => QCloseCodes.ProtocolError,
            QDisconnectReason.SendBufferFull => QCloseCodes.SendBufferFull,
            _ => QCloseCodes.Normal,
        };
        _ = CloseAsync(code);
    }

    private void BeginClose(QDisconnectInfo info)
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0) return;
        _disconnectInfo = info;

        // After a clean remote close, still dispatch what already arrived; otherwise drop it.
        if (info.Reason != QDisconnectReason.RemoteClose)
            _discardInbound = true;

        if (info.Reason is QDisconnectReason.LocalClose ||
            info is { Reason: QDisconnectReason.RemoteClose, ErrorCode: QCloseCodes.Normal or null })
            _logger.LogInformation("Connection {Remote} closed: {Reason}", RemoteEndPoint, info);
        else
            _logger.LogWarning(info.Exception, "Connection {Remote} lost: {Reason}", RemoteEndPoint, info);

        foreach (var stream in _outbound.Values)
            stream.MarkClosed();

        try
        {
            _lifetime.Cancel();
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error cancelling connection lifetime");
        }

        _closed.TrySetResult(info);

        var handlers = Closed;
        if (handlers is not null)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    handlers(info);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Error in connection closed handler");
                }
            });
        }
    }

    /// <summary>
    /// Closes the connection: flushes pending calls (briefly), tells the peer <paramref name="errorCode"/>
    /// and releases everything. Safe to call any number of times and after a remote close.
    /// </summary>
    public Task CloseAsync(i64 errorCode = QCloseCodes.Normal)
    {
        lock (_closeLock)
            return _closeTask ??= CloseCoreAsync(errorCode);
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private async Task CloseCoreAsync(i64 errorCode)
    {
        if (!IsClosed && _connection is not null)
        {
            // We are leaving: stop handling incoming calls, but let calls we already queued reach the peer.
            _discardInbound = true;
            foreach (var stream in _outbound.Values)
                stream.CompleteWrites();
            await Task.WhenAny(Task.WhenAll(_outbound.Values.Select(s => s.Completion)), Task.Delay(GracefulCloseTimeout));
        }

        BeginClose(new QDisconnectInfo(QDisconnectReason.LocalClose, errorCode));

        if (_connection is not null)
        {
            try
            {
                await _connection.CloseAsync(errorCode).AsTask().WaitAsync(GracefulCloseTimeout);
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error closing connection {Remote}", RemoteEndPoint);
            }
        }

        await Task.WhenAny(Task.WhenAll(_tasks), Task.Delay(GracefulCloseTimeout));

        foreach (var channel in _inbound.Values)
        {
            channel.ReleasePartial();
            await channel.Stream.DisposeAsync();
        }

        foreach (var stream in _outbound.Values)
            await stream.DisposeAsync();

        if (_controlStream is not null)
            await DisposeQuietly(_controlStream);

        if (_connection is not null)
        {
            try
            {
                await _connection.DisposeAsync();
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error disposing connection");
            }
        }
    }

    private void Track(Task task) => _tasks.Add(task);

    private async Task DisposeQuietly(QuicStream stream)
    {
        try
        {
            await stream.DisposeAsync();
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error disposing stream {StreamId}", stream.Id);
        }
    }

    #endregion

    public override string ToString() => $"RPC connection {RemoteEndPoint}";

    [ExcludeFromInterception]
    private sealed class InboundChannel(QStream stream, RpcImplementationRegistration registration, u32 mappingId)
    {
        public QStream Stream { get; } = stream;
        public IRpcSystemDescriptor Descriptor { get; } = registration.Descriptor;
        public IRpcSystem Implementation { get; } = registration.Implementation;
        public u32 MappingId { get; } = mappingId;
        public bool Ended { get; set; }

        public u8[]? Partial { get; private set; }
        public i32 PartialLength { get; private set; }
        public i32 PartialFilled { get; set; }
        public u16 PartialMethod { get; private set; }
        public bool HasPartial => Partial is not null;

        public void BeginPartial(u16 methodId, i32 length)
        {
            Partial = ArrayPool<u8>.Shared.Rent(length);
            PartialLength = length;
            PartialFilled = 0;
            PartialMethod = methodId;
        }

        public void ReleasePartial()
        {
            if (Partial is null) return;
            ArrayPool<u8>.Shared.Return(Partial);
            Partial = null;
        }
    }
}
