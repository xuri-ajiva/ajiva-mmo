using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Link.Mux;
using Engine.Common.Core.Networking.Replay;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Interception;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Networking.Link;

/// <summary>
/// Link side of one transport connection: runs the handshake, opens one outbound stream per system the peer
/// implements, accepts the peer's streams, dispatches incoming calls and tracks the connection's lifetime.
/// </summary>
/// <remarks>
/// The connection ends exactly once; <see cref="Closed"/> then fires with the reason. Owners must still call
/// <see cref="DisposeAsync"/> (or <see cref="CloseAsync"/>) to release the transport.
/// </remarks>
[ExcludeFromInterception]
public sealed class LinkConnection : IStreamHandler, IAsyncDisposable
{
    public static TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a silent peer is tolerated before the connection is considered lost. Transports send keep-alives
    /// at a third of this, so a healthy but idle connection never times out. Raised while a debugger is attached
    /// so breakpoints don't drop connections. Read when a transport opens a connection.
    /// </summary>
    public static TimeSpan IdleTimeout { get; set; } =
        Debugger.IsAttached ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(30);

    /// <summary>
    /// Most outbound data one connection may have queued (sent by callers, not yet taken by the transport) across the
    /// systems that share the connection's budget. Sending past it closes the connection with
    /// <see cref="LinkCodes.SendBufferFull"/> instead of blocking the caller. Systems with their own
    /// <see cref="RpcSystemAttribute.SendBufferBytes"/> are budgeted separately. The default fits one default-size
    /// payload with room to spare; lower it on servers with many connections. Read when a connection is created.
    /// </summary>
    public static i64 SendBufferLimit { get; set; } = 2L * RpcLimits.DefaultMaxPayloadBytes;

    /// <summary>Queued outbound data above which <see cref="LinkPeer.IsSendCongested"/> reports true.</summary>
    public static i64 SendCongestionThreshold { get; set; } = 1024 * 1024;
    private static readonly TimeSpan StreamBindTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan GracefulCloseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Messages up to this size are dispatched straight from the pipe; bigger ones are accumulated.</summary>
    private const i32 InlineThreshold = 256 * 1024;

    private readonly RpcSystemRegistry _registry;
    private readonly IRpcContext _owner;
    private readonly ILogger _logger;
    private readonly LinkMetrics? _metrics;
    private readonly Instrumentation? _instrumentation;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly LinkSendBuffer _sendBuffer = new(SendBufferLimit);
    private readonly ConcurrentDictionary<IRpcSystemDescriptor, LinkSendBuffer> _systemSendBuffers = new();
    private readonly ConcurrentDictionary<Type, LinkStream> _outbound = new();
    private readonly ConcurrentDictionary<Type, RecordingOutbound> _recordingOutbound = new();
    private volatile LinkRecordingTarget? _recording;
    private readonly ConcurrentDictionary<i64, InboundChannel> _inbound = new();
    private readonly ConcurrentBag<Task> _tasks = [];
    private readonly TaskCompletionSource<LinkDisconnectInfo> _closed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Lock _modeLock = new();
    private readonly Lock _closeLock = new();
    private volatile PollMode _mode;
    private IRpcContext? _continuousContext;
    private bool _warnedPollWhileContinuous;

    /// <summary>Those of <see cref="_inbound"/> that <see cref="Poll"/> dispatches. Replaced when one is added.</summary>
    private volatile InboundChannel[] _polled = [];

    /// <summary>Something arrived since the last <see cref="Poll"/>. 1 at first, for what came before anyone listened.</summary>
    private i32 _arrived = 1;

    /// <summary>The server knows that <see cref="_arrived"/> is set, and that calls are held.</summary>
    private i32 _reportedArrival, _reportedHeld;

    /// <summary>Those of <see cref="_outbound"/>. Replaced when they are opened.</summary>
    private volatile LinkStream[] _outboundStreams = [];
    private volatile LinkServer? _server;
    private volatile LinkServerConnection? _serverConnection;

    private ILinkTransportConnection? _transport;
    private LinkTransportStream? _controlStream;
    private IReadOnlyDictionary<u32, SystemMappings> _mappings = new Dictionary<u32, SystemMappings>();
    private bool _isClient;
    private LinkServerAccess? _serverAccess;
    private i32 _closeStarted;
    private volatile bool _discardInbound;
    private LinkDisconnectInfo? _disconnectInfo;
    private Task? _closeTask;

    private enum PollMode
    {
        None,
        Manual,
        Continuous,
    }

    /// <param name="owner">The connection object this belongs to; per-connection implementations are made for it.</param>
    /// <param name="transport">The transport's scheme, for metrics.</param>
    /// <param name="metrics">Where this connection is measured; <c>null</c> to not measure it.</param>
    /// <param name="instrumentation">Records received traced calls; <c>null</c> dispatches them untraced.</param>
    public LinkConnection(RpcSystemRegistry registry, ILogger logger, IRpcContext owner, string transport,
        LinkMetrics? metrics, Instrumentation? instrumentation)
    {
        _registry = registry;
        _logger = logger;
        _owner = owner;
        Transport = transport;
        _metrics = metrics;
        _instrumentation = instrumentation;
    }

    /// <summary>Raised once, on a thread-pool thread, when the connection ends for any reason.</summary>
    public event Action<LinkDisconnectInfo>? Closed;

    public bool IsClosed => Volatile.Read(ref _closeStarted) != 0;

    /// <inheritdoc cref="IStreamHandler.SendBufferedBytes"/>
    public i64 SendBufferedBytes => _sendBuffer.Buffered;
    public LinkDisconnectInfo? DisconnectInfo => _disconnectInfo;

    /// <summary>Completes with the disconnect reason when the connection ends.</summary>
    public Task<LinkDisconnectInfo> Completion => _closed.Task;

    public IReadOnlyCollection<SystemMappings> Mappings => _mappings.Values.ToArray();
    public IPEndPoint? RemoteEndPoint => _transport?.RemoteEndPoint;
    public IPEndPoint? LocalEndPoint => _transport?.LocalEndPoint;

    /// <summary>Server side: the roles and grants the access policy gave the peer. <c>null</c> on the client.</summary>
    public LinkAccess? PeerAccess { get; private set; }

    public string Transport { get; }
    internal bool IsClient => _isClient;

    internal IEnumerable<LinkChannelCounters> ChannelCounters
        => _inbound.Values.Select(c => c.Counters).Concat(_outbound.Values.Select(s => s.Counters!));

    /// <summary>The shared send budget, which <see cref="SendBufferedBytes"/> reports.</summary>
    internal LinkSendBuffer SharedSendBuffer => _sendBuffer;

    /// <summary>The send budgets of systems with their own <see cref="RpcSystemAttribute.SendBufferBytes"/>.</summary>
    internal IEnumerable<KeyValuePair<IRpcSystemDescriptor, LinkSendBuffer>> SystemSendBuffers => _systemSendBuffers;

    /// <summary>Server side: from now on the server hears when there is something to poll, and can hold calls back.</summary>
    internal void AttachServer(LinkServer server, LinkServerConnection serverConnection)
    {
        _serverConnection = serverConnection;
        _server = server;
        ReportArrival();
    }

    /// <summary>On a network thread, after something was added to what <see cref="Poll"/> reads.</summary>
    private void OnInboundData()
    {
        if (_mode == PollMode.Continuous) return;
        Volatile.Write(ref _arrived, 1);
        ReportArrival();
    }

    private void ReportArrival()
    {
        if (!IsClosed && _server is { PollsConnections: true } server && _serverConnection is { } connection &&
            Interlocked.Exchange(ref _reportedArrival, 1) == 0)
            server.HasArrived(connection);
    }

    /// <summary>The server is about to poll: what arrives from now on has to be reported again.</summary>
    internal void TakeArrival() => Interlocked.Exchange(ref _reportedArrival, 0);

    /// <summary>
    /// Whether a call this thread just queued waits for the end of the tick, in which case the connection gets a
    /// <see cref="SendHeld"/> then.
    /// </summary>
    internal bool Hold()
    {
        if (LinkSendBatch.Current is not { } batch || batch != _server?.SendBatch) return false;
        if (Interlocked.Exchange(ref _reportedHeld, 1) == 0) batch.Add(this);
        return true;
    }

    /// <summary>Hands the calls that wait to the transport on this thread. Doesn't wait for the network and never throws.</summary>
    internal void SendHeld()
    {
        Interlocked.Exchange(ref _reportedHeld, 0); // before looking: a call that comes later has to report again
        if (_transport is LinkMuxConnection mux)
        {
            mux.SendQueued();
            return;
        }

        foreach (var stream in _outboundStreams) stream.SendQueued();
    }

    #region Setup

    /// <summary>Takes ownership of <paramref name="transport"/> and runs the client side of the handshake on it.</summary>
    /// <exception cref="LinkAccessDeniedException">The server refused <paramref name="accessToken"/> or this peer.</exception>
    public Task InitClientAsync(ILinkTransportConnection transport, LinkAccessToken? accessToken, CancellationToken token)
        => InitAsync(transport, isClient: true, accessToken, serverAccess: null, token);

    /// <summary>Takes ownership of <paramref name="transport"/> and runs the server side of the handshake on it.</summary>
    /// <exception cref="LinkAccessDeniedException">The peer was refused by <paramref name="access"/>.</exception>
    public Task InitServerAsync(ILinkTransportConnection transport, LinkServerAccess access, CancellationToken token)
        => InitAsync(transport, isClient: false, accessToken: null, access, token);

    private async Task InitAsync(ILinkTransportConnection transport, bool isClient, LinkAccessToken? accessToken,
        LinkServerAccess? serverAccess, CancellationToken token)
    {
        if (_transport is not null) throw new InvalidOperationException("Connection is already initialized.");
        _transport = transport;
        _isClient = isClient;
        _serverAccess = serverAccess;

        var started = Stopwatch.GetTimestamp();
        try
        {
            await HandshakeAsync(transport, isClient, accessToken, serverAccess, token);
        }
        catch (Exception e) when (!token.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            _metrics?.HandshakeFailed(this, e);
            throw;
        }

        _metrics?.HandshakeCompleted(this, started);
    }

    private async Task HandshakeAsync(ILinkTransportConnection transport, bool isClient, LinkAccessToken? accessToken,
        LinkServerAccess? serverAccess, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        timeout.CancelAfter(HandshakeTimeout);
        try
        {
            List<SystemMappings> mappings;
            if (isClient)
            {
                _controlStream = await transport.OpenControlStreamAsync(timeout.Token);
                mappings = await RpcHandshake.OfferAsync(_controlStream.Stream, _registry, accessToken, timeout.Token);
            }
            else
            {
                _controlStream = await transport.AcceptControlStreamAsync(timeout.Token);
                var peer = new LinkPeerInfo(transport.RemoteEndPoint, transport.LocalEndPoint);
                (mappings, var access) = await RpcHandshake.AcceptAsync(_controlStream.Stream, _registry, serverAccess!,
                    peer, _logger, timeout.Token);
                PeerAccess = access;
            }

            _mappings = mappings.ToDictionary(m => m.Id);
            _logger.LogInformation("RPC handshake with {Remote} done, {Count} systems negotiated: {Systems}",
                transport.RemoteEndPoint, mappings.Count, string.Join(", ", mappings.Select(m => $"{_registry.Describe(m.SystemId)} [{m.Flags}]")));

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
        var opened = new List<LinkStream>();
        foreach (var mapping in _mappings.Values)
        {
            if (!mapping.Flags.HasFlag(peerImplements)) continue;
            if (!_registry.TryGetProxy(mapping.SystemId, out var descriptor)) continue;

            var transportStream = await _transport!.OpenOutboundStreamAsync(token);
            BinaryPrimitives.WriteUInt32LittleEndian(header, mapping.Id);
            await transportStream.Stream.WriteAsync(header, token);

            var sendBuffer = descriptor.SendBufferBytes > 0
                ? _systemSendBuffers.GetOrAdd(descriptor, d => new LinkSendBuffer(d.SendBufferBytes))
                : _sendBuffer;
            var stream = new LinkStream(transportStream, _logger, OnStreamTerminated, _lifetime.Token,
                sendBuffer, OnSendBufferFull, new LinkChannelCounters(descriptor, LinkDirection.Transmit),
                descriptor.MaxPayloadBytes, connection: this);
            _outbound[descriptor.SystemType] = stream;
            opened.Add(stream);
        }

        _outboundStreams = [.. opened];
    }

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            LinkTransportStream transportStream;
            try
            {
                transportStream = await _transport!.AcceptInboundStreamAsync(_lifetime.Token);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // This is where a peer close, idle timeout or network loss shows up first.
                var info = Classify(e);
                if (info.Reason == LinkDisconnectReason.ProtocolError) Fail(info);
                else BeginClose(info);
                return;
            }

            Track(BindInboundStreamAsync(transportStream));
        }
    }

    private bool TryGetImplementation(RpcSystemId system, [NotNullWhen(true)] out RpcImplementationRegistration? implementation)
    {
        // A server serves only what it was configured with; a client implements what its process registered.
        if (_serverAccess is not null)
            return _serverAccess.Served.TryResolveImplementation(system, _owner, out implementation);
        var found = _registry.TryGetImplementation(system, out var shared);
        implementation = found ? shared : null;
        return found;
    }

    private async Task BindInboundStreamAsync(LinkTransportStream transportStream)
    {
        try
        {
            var header = new u8[4];
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
            {
                timeout.CancelAfter(StreamBindTimeout);
                try
                {
                    await transportStream.Stream.ReadExactlyAsync(header, timeout.Token);
                }
                catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
                {
                    throw new RpcProtocolException($"Peer did not identify stream {transportStream.Id} within {StreamBindTimeout}.");
                }
                catch (EndOfStreamException e)
                {
                    throw new RpcProtocolException($"Peer closed stream {transportStream.Id} before identifying it.", e);
                }
            }

            var id = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (!_mappings.TryGetValue(id, out var mapping))
                throw new RpcProtocolException($"Peer opened a stream for unknown system id {id}.");

            var weImplement = _isClient ? RpcSystemSideFlags.ClientHasImple : RpcSystemSideFlags.ServerHasImple;
            if (!mapping.Flags.HasFlag(weImplement) || !TryGetImplementation(mapping.SystemId, out var implementation))
                throw new RpcProtocolException(
                    $"Peer opened a stream for {_registry.Describe(mapping.SystemId)}, which this side does not implement.");

            var onArrival = implementation.Descriptor.DispatchMode == RpcDispatch.OnArrival;
            var stream = new LinkStream(transportStream, _logger, OnStreamTerminated, _lifetime.Token,
                onInboundData: onArrival ? null : OnInboundData);
            var channel = new InboundChannel(stream, implementation, id);
            bool closed;
            lock (_modeLock)
            {
                closed = IsClosed;
                if (!closed)
                {
                    if (_inbound.Values.Any(c => c.MappingId == id) || !_inbound.TryAdd(stream.Id, channel))
                        throw new RpcProtocolException($"Peer opened a second stream for {_registry.Describe(mapping.SystemId)}.");
                    if (onArrival)
                        StartChannelLoop(channel, _owner);
                    else if (_mode == PollMode.Continuous)
                        StartChannelLoop(channel, _continuousContext!);
                    else
                        _polled = [.. _polled, channel];
                }
            }

            if (closed)
            {
                channel.StopReading();
                await stream.DisposeAsync();
            }
            else OnInboundData(); // it may have had something before it could be polled
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            await DisposeQuietly(transportStream);
        }
        catch (Exception e)
        {
            await DisposeQuietly(transportStream);
            if (!IsClosed)
                Fail(Classify(e));
        }
    }

    #endregion

    #region IStreamHandler

    public IRpcOutbound GetStreamFor<T>() where T : IRpcSystem
    {
        if (IsClosed)
            throw new RpcConnectionClosedException($"Connection to {RemoteEndPoint} is closed ({_disconnectInfo}).",
                _disconnectInfo?.Exception);
        if (_outbound.TryGetValue(typeof(T), out var stream))
            return _recording is { } recording ? RecordingStreamFor<T>(stream, recording) : stream;
        if (_transport is null)
            throw new RpcConnectionClosedException("Connection is not established yet.");

        throw new RpcSystemNotAvailableException(
            $"RPC system '{typeof(T).Name}' is not available on this connection: the peer does not implement it, or it is not registered as a proxy on this side.");
    }

    private RecordingOutbound RecordingStreamFor<T>(LinkStream stream, LinkRecordingTarget recording)
        where T : IRpcSystem
    {
        if (_recordingOutbound.TryGetValue(typeof(T), out var wrapper) && wrapper.Target == recording)
            return wrapper;
        wrapper = new RecordingOutbound(stream, recording, RpcSystemDescriptors.Get<T>().SystemSignature);
        _recordingOutbound[typeof(T)] = wrapper;
        return wrapper;
    }

    /// <summary>
    /// Records this connection's calls, both directions, into <paramref name="recorder"/> as a new recorded
    /// connection named <paramref name="label"/>; <c>null</c> stops recording. Received calls are recorded before
    /// they are dispatched, because a handler may write into a <c>Span&lt;T&gt;</c> view of the payload.
    /// </summary>
    public void Record(LinkRecorder? recorder, string label)
        => _recording = recorder is null ? null : new LinkRecordingTarget(recorder, recorder.AddConnection(label));

    public void Poll(IRpcContext context)
    {
        if (_mode != PollMode.Manual && !StartPolling()) return;
        if (Interlocked.Exchange(ref _arrived, 0) == 0) return;
        foreach (var channel in _polled) PollChannel(channel, context);
    }

    private bool StartPolling()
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

                return false;
            }

            _mode = PollMode.Manual;
            return true;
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
            {
                if (!channel.OnArrival) // already running
                    StartChannelLoop(channel, context);
            }
        }
    }

    #endregion

    #region Inbound dispatch

    private void PollChannel(InboundChannel channel, IRpcContext context)
    {
        if (!channel.StartReading()) return;
        var ended = true;
        try
        {
            ended = DispatchArrived(channel, context);
        }
        catch (Exception e)
        {
            Fail(Classify(e));
        }
        finally
        {
            channel.EndReading(ended);
        }
    }

    /// <summary>Returns true at the end of the stream.</summary>
    private bool DispatchArrived(InboundChannel channel, IRpcContext context)
    {
        while (channel.Stream.Reader.TryRead(out var result))
        {
            var left = Dispatch(channel, result, context);
            if (HasEnded(channel, result, left)) return true;
            if (left == result.Buffer.Length) return false; // waiting for more data
        }

        return false;
    }

    /// <summary>Dispatches what was read and returns how much of it has to wait for the rest of its message.</summary>
    private i64 Dispatch(InboundChannel channel, in ReadResult result, IRpcContext context)
    {
        var buffer = result.Buffer;
        var length = 0L;
        try
        {
            if (_discardInbound) buffer = buffer.Slice(buffer.End);
            else ProcessBuffer(channel, ref buffer, context);
            length = buffer.Length;
        }
        finally
        {
            channel.Stream.Reader.AdvanceTo(buffer.Start, buffer.End);
        }

        return length;
    }

    /// <param name="left">What <see cref="Dispatch(InboundChannel, in ReadResult, IRpcContext)"/> returned.</param>
    private bool HasEnded(InboundChannel channel, in ReadResult result, i64 left)
    {
        if (result.IsCanceled) return true; // this side disposed the stream
        if (!result.IsCompleted) return false;
        if ((left > 0 || channel.HasPartial) && !IsClosed)
            _logger.LogWarning("Stream {StreamId} for {System} ended in the middle of a message", channel.Stream.Id,
                channel.Descriptor.SystemType.Name);

        // The peer finished its stream: it is shutting down. The connection close normally follows right away;
        // if it doesn't, close our side after a grace period.
        if (!IsClosed)
            Track(CloseAfterGraceAsync());
        return true;
    }

    private void StartChannelLoop(InboundChannel channel, IRpcContext context)
        => Track(Task.Run(() => RunChannelAsync(channel, context)));

    private async Task RunChannelAsync(InboundChannel channel, IRpcContext context)
    {
        if (!channel.StartReading()) return;
        try
        {
            while (true)
            {
                // No cancellation token: the pipe completes when the stream ends or the connection closes,
                // and whatever arrived before that is still dispatched.
                var result = await channel.Stream.Reader.ReadAsync();
                var left = Dispatch(channel, result, context);
                if (HasEnded(channel, result, left)) return;
            }
        }
        catch (Exception e)
        {
            if (!IsClosed)
                Fail(Classify(e));
        }
        finally
        {
            channel.EndReading(ended: true);
        }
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

        BeginClose(new LinkDisconnectInfo(LinkDisconnectReason.RemoteClose, LinkCodes.Normal));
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
                    Dispatch(channel, context, channel.PartialHeader, partial.AsSpan(0, channel.PartialLength));
                }
                finally
                {
                    channel.ReleasePartial();
                }

                continue;
            }

            if (!MessageHeader.TryRead(buffer, out var header)) return;
            var payloadLength = header.ReadPayloadLength();
            if (payloadLength > channel.Descriptor.MaxPayloadBytes)
                throw new RpcProtocolException(
                    $"Peer sent a {payloadLength} byte message for {channel.Descriptor.SystemType.Name}; the limit is {channel.Descriptor.MaxPayloadBytes}.");

            var length = (i32)header.BodyLength;
            var total = MessageHeader.Size + length;
            if (buffer.Length >= total)
            {
                var body = buffer.Slice(MessageHeader.Size, length);
                if (body.IsSingleSegment)
                {
                    Dispatch(channel, context, header, body.FirstSpan);
                }
                else
                {
                    var rented = ArrayPool<u8>.Shared.Rent(length);
                    try
                    {
                        body.CopyTo(rented);
                        Dispatch(channel, context, header, rented.AsSpan(0, length));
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
                channel.BeginPartial(header, length);
                buffer = buffer.Slice(MessageHeader.Size);
                continue;
            }

            return;
        }
    }

    /// <param name="body">The optional fields <paramref name="header"/> announces, then the payload.</param>
    private void Dispatch(InboundChannel channel, IRpcContext context, MessageHeader header, ReadOnlySpan<u8> body)
    {
        u16 methodId = header.MethodId;
        channel.Counters.Count(methodId, MessageHeader.Size + body.Length);

        RpcTraceContext? trace = null;
        if ((header.Flags & MessageFlags.TraceContext) != 0)
            trace = RpcTraceContext.Read(body);
        var payload = body[header.OptionalFieldsSize..];

        if (_recording is { } recording)
            recording.Recorder.RecordReceived(recording.Connection, channel.Descriptor.SystemSignature, methodId, payload);

        using var span = trace is { } remote && _instrumentation is { } instrumentation
            ? instrumentation.BeginTrace(TraceName(channel.Descriptor, methodId), remote.ToActivityContext(),
                ActivityKind.Server)
            : default;
        var timing = _metrics?.StartDispatchTiming(channel.Counters) ?? 0;
        try
        {
            channel.Descriptor.Dispatch(channel.Implementation, context, methodId, payload);
            if (timing != 0)
                _metrics!.DispatchTimed(channel.Descriptor, timing);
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

    private static string TraceName(IRpcSystemDescriptor descriptor, u16 methodId)
        => methodId >= 1 && methodId <= descriptor.MethodNames.Count
            ? $"{descriptor.Name}/{descriptor.MethodNames[methodId - 1]}"
            : $"{descriptor.Name}/{methodId}";

    #endregion

    #region Lifetime

    private LinkDisconnectInfo Classify(Exception exception)
        => _transport?.Classify(exception) ?? LinkDisconnectInfo.From(exception);

    private void OnStreamTerminated(LinkStream stream, Exception? error)
    {
        // A clean end of an inbound stream is handled by its channel; failures end the connection.
        if (error is not null && !IsClosed)
            BeginClose(Classify(error));
    }

    private void OnSendBufferFull(LinkStream stream)
    {
        if (IsClosed) return;
        Fail(new LinkDisconnectInfo(LinkDisconnectReason.SendBufferFull, LinkCodes.SendBufferFull));
    }

    private void Fail(LinkDisconnectInfo info)
    {
        BeginClose(info);
        var code = info.Reason switch
        {
            LinkDisconnectReason.ProtocolError => LinkCodes.ProtocolError,
            LinkDisconnectReason.SendBufferFull => LinkCodes.SendBufferFull,
            _ => LinkCodes.Normal,
        };
        _ = CloseAsync(code);
    }

    private void BeginClose(LinkDisconnectInfo info)
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0) return;
        _disconnectInfo = info;

        // After a clean remote close, still dispatch what already arrived; otherwise drop it.
        if (info.Reason != LinkDisconnectReason.RemoteClose)
            _discardInbound = true;

        if (info.Reason is LinkDisconnectReason.LocalClose ||
            info is { Reason: LinkDisconnectReason.RemoteClose, ErrorCode: LinkCodes.Normal or null })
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
    public Task CloseAsync(i64 errorCode = LinkCodes.Normal)
    {
        lock (_closeLock)
            return _closeTask ??= CloseCoreAsync(errorCode);
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private async Task CloseCoreAsync(i64 errorCode)
    {
        if (!IsClosed && _transport is not null)
        {
            // We are leaving: stop handling incoming calls, but let calls we already queued reach the peer.
            _discardInbound = true;
            foreach (var stream in _outbound.Values)
                stream.CompleteWrites();
            await Task.WhenAny(Task.WhenAll(_outbound.Values.Select(s => s.Completion)), Task.Delay(GracefulCloseTimeout));
        }

        BeginClose(new LinkDisconnectInfo(LinkDisconnectReason.LocalClose, errorCode));

        if (_transport is not null)
        {
            try
            {
                await _transport.CloseAsync(errorCode, CancellationToken.None).AsTask().WaitAsync(GracefulCloseTimeout);
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error closing connection {Remote}", RemoteEndPoint);
            }
        }

        // Channel loops end once their stream's pipe completes, which a peer that keeps its side open never does.
        // When what's left is discarded anyway, end the streams first instead of waiting the loops out; after a
        // clean remote close the loops still dispatch what arrived, and the peer has finished its streams.
        if (_discardInbound)
        {
            foreach (var channel in _inbound.Values)
                await channel.Stream.DisposeAsync();
        }

        await Task.WhenAny(Task.WhenAll(_tasks), Task.Delay(GracefulCloseTimeout));

        foreach (var channel in _inbound.Values)
        {
            channel.StopReading();
            await channel.Stream.DisposeAsync();
        }

        foreach (var stream in _outbound.Values)
            await stream.DisposeAsync();

        if (_controlStream is not null)
            await DisposeQuietly(_controlStream);

        if (_transport is not null)
        {
            try
            {
                await _transport.DisposeAsync();
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error disposing connection");
            }
        }

        _metrics?.ConnectionClosed(this);
        (_server, _serverConnection) = (null, null);
    }

    private void Track(Task task) => _tasks.Add(task);

    private async Task DisposeQuietly(LinkTransportStream stream)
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

    public override string ToString() => $"Link connection {RemoteEndPoint}";

    [ExcludeFromInterception]
    private sealed class InboundChannel(LinkStream stream, RpcImplementationRegistration registration, u32 mappingId)
    {
        public LinkStream Stream { get; } = stream;
        public IRpcSystemDescriptor Descriptor { get; } = registration.Descriptor;
        public IRpcSystem Implementation { get; } = registration.Implementation;
        public u32 MappingId { get; } = mappingId;
        public LinkChannelCounters Counters { get; } = new(registration.Descriptor, LinkDirection.Receive);

        /// <summary>Runs its own loop from the start, whatever the connection's mode; see <see cref="RpcDispatch.OnArrival"/>.</summary>
        public bool OnArrival => Descriptor.DispatchMode == RpcDispatch.OnArrival;

        private const i32 Idle = 0, Reading = 1, Ended = 2;

        /// <summary>
        /// Who may complete the reader. A handler reads right from the pipe's memory, which completing the reader gives
        /// away, so nobody else may do it while one runs.
        /// </summary>
        private i32 _reading;

        /// <summary>Before using the stream's reader. False if another thread does, or the channel has ended.</summary>
        public bool StartReading() => Interlocked.CompareExchange(ref _reading, Reading, Idle) == Idle;

        /// <param name="ended">Nothing more is to be read.</param>
        public void EndReading(bool ended)
        {
            if (!ended && Interlocked.CompareExchange(ref _reading, Idle, Reading) == Reading) return;
            _reading = Ended;
            Complete();
        }

        /// <summary>The connection is closed. If something is being dispatched, the channel ends right after it.</summary>
        public void StopReading()
        {
            if (Interlocked.Exchange(ref _reading, Ended) == Idle) Complete();
        }

        private void Complete()
        {
            ReleasePartial();
            Stream.Reader.Complete();
        }

        public u8[]? Partial { get; private set; }
        public i32 PartialLength { get; private set; }
        public i32 PartialFilled { get; set; }
        public MessageHeader PartialHeader { get; private set; }
        public bool HasPartial => Partial is not null;

        /// <param name="length">The body length: optional fields and payload.</param>
        public void BeginPartial(MessageHeader header, i32 length)
        {
            Partial = ArrayPool<u8>.Shared.Rent(length);
            PartialLength = length;
            PartialFilled = 0;
            PartialHeader = header;
        }

        public void ReleasePartial()
        {
            if (Partial is null) return;
            ArrayPool<u8>.Shared.Return(Partial);
            Partial = null;
        }
    }
}
