using System.Collections.Concurrent;
using System.Net;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Replay;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Interception;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Networking.Link;

/// <summary>An RPC endpoint on one connection: the client itself, or one client as seen by the server.</summary>
public abstract class LinkPeer(RpcSystemRegistry registry, ILogger logger) : IRpcContext
{
    private readonly ConcurrentDictionary<Type, IRpcSystem> _proxies = new();
    private volatile ConnectionState _state = ConnectionState.Disconnected;

    public ConnectionState State
    {
        get => _state;
        protected set => _state = value;
    }

    public bool IsConnected => State == ConnectionState.Connected;
    public bool IsNotConnected => !IsConnected;
    public abstract IStreamHandler StreamHandler { get; }

    /// <summary>Outbound bytes queued for this peer that the transport has not taken yet.</summary>
    public i64 SendBufferedBytes => StreamHandler.SendBufferedBytes;

    /// <summary>
    /// True while more than <see cref="LinkConnection.SendCongestionThreshold"/> is queued for this peer:
    /// it reads slower than we send. Skip or merge non-essential updates (e.g. positions) for it until this clears;
    /// if the queue keeps growing past <see cref="LinkConnection.SendBufferLimit"/> the peer is disconnected.
    /// </summary>
    public bool IsSendCongested => SendBufferedBytes > LinkConnection.SendCongestionThreshold;
    public ILogger Logger => logger;
    protected RpcSystemRegistry Registry => registry;

    /// <summary>Raised once per connection when it ends, whichever side ended it. Runs on a thread-pool thread.</summary>
    public event Action<LinkPeer, LinkDisconnectInfo>? Disconnected;

    /// <summary>
    /// A proxy for calling <typeparamref name="TProxy"/> on the peer. Proxies are cached and stay valid across
    /// reconnects; calls throw <see cref="RpcConnectionClosedException"/> while disconnected.
    /// </summary>
    public TProxy GetProxy<TProxy>() where TProxy : IRpcSystem
        => (TProxy)_proxies.GetOrAdd(typeof(TProxy), _ => registry.CreateProxy<TProxy>(this));

    protected void RaiseDisconnected(LinkDisconnectInfo info)
    {
        try
        {
            Disconnected?.Invoke(this, info);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error in Disconnected handler");
        }
    }
}

public sealed class LinkClient(LinkTransports transports, Uri? address, RpcSystemRegistry registry,
    LinkMetrics metrics, ILogger<LinkClient> logger) : LinkPeer(registry, logger), IAsyncDisposable
{
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private LinkConnection? _handler;
    private volatile bool _continuous;

    public override IStreamHandler StreamHandler => (IStreamHandler?)_handler ?? NotConnectedStreamHandler.Instance;
    public LinkDisconnectInfo? LastDisconnect { get; private set; }

    /// <summary>Where <see cref="ConnectAsync"/> connects to when it is not given an address.</summary>
    public Uri? Address { get; private set; } = address;

    /// <summary>Sent in the handshake of every following <see cref="ConnectAsync"/>; <c>null</c> connects as <see cref="LinkRole.Public"/>.</summary>
    public LinkAccessToken? AccessToken { get; set; }

    public IPEndPoint? RemoteEndPoint => _handler?.RemoteEndPoint;

    private sealed record Recording(LinkRecorder Recorder, string Label);

    private volatile Recording? _recording;

    /// <summary>
    /// Records this client's calls, both directions, into <paramref name="recorder"/>. The current connection and
    /// every reconnect each become a recorded connection named <paramref name="label"/>. <c>null</c> stops recording.
    /// </summary>
    public void Record(LinkRecorder? recorder, string label)
    {
        _recording = recorder is null ? null : new Recording(recorder, label);
        _handler?.Record(recorder, label);
    }

    /// <summary>
    /// Connects and negotiates RPC systems. Does nothing if already connected or connecting.
    /// </summary>
    /// <exception cref="LinkAccessDeniedException">The server refused <see cref="AccessToken"/> or this peer.</exception>
    /// <param name="address">
    /// A <see cref="LinkAddress"/> such as <c>quic://host:port</c>; it replaces <see cref="Address"/>.
    /// </param>
    [ExcludeFromInterception]
    public async ValueTask ConnectAsync(Instrumentation instrumentation, string? address = null,
        CancellationToken token = default)
    {
        await _connectLock.WaitAsync(token);
        try
        {
            if (State != ConnectionState.Disconnected) return;

            if (address is not null)
                Address = LinkAddress.Parse(address);
            var target = Address ?? throw new InvalidOperationException("No address to connect to.");
            var transport = transports.Get(target.Scheme);

            Logger.LogInformation("Connecting to server at {Address}", target);
            State = ConnectionState.Connecting;

            ILinkTransportConnection? connection = null;
            LinkConnection? handler = null;
            try
            {
                connection = await transport.ConnectAsync(target, token);
                handler = new LinkConnection(Registry, Logger, this, transport.Scheme, metrics, instrumentation);
                if (_recording is { } recording)
                    handler.Record(recording.Recorder, recording.Label);
                handler.Closed += info => OnHandlerClosed(handler, info);
                await handler.InitClientAsync(connection, AccessToken, token);

                _handler = handler;
                State = ConnectionState.Connected;
                if (_continuous)
                    handler.PollContinuously(this);
            }
            catch (Exception e)
            {
                _handler = null;
                State = ConnectionState.Disconnected;
                if (handler is not null)
                    await handler.CloseAsync(LinkCodes.HandshakeFailed);
                else if (connection is not null)
                    await connection.DisposeAsync();
                Logger.LogError(e, "Failed to connect to server at {Address}", target);
                throw;
            }

            // The connection may already have dropped between the handshake and publishing the handler.
            if (handler.DisconnectInfo is { } early)
                OnHandlerClosed(handler, early);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>Gracefully closes the connection (queued calls are flushed briefly). Safe to call repeatedly.</summary>
    public async Task DisconnectAsync()
    {
        await _connectLock.WaitAsync();
        try
        {
            var handler = Interlocked.Exchange(ref _handler, null);
            if (handler is null)
            {
                State = ConnectionState.Disconnected;
                return;
            }

            State = ConnectionState.Disconnecting;
            Logger.LogInformation("Disconnecting from server at {EndPoint}", handler.RemoteEndPoint);
            await handler.CloseAsync(LinkCodes.Normal);
            State = ConnectionState.Disconnected;

            var info = handler.DisconnectInfo ?? new LinkDisconnectInfo(LinkDisconnectReason.LocalClose, LinkCodes.Normal);
            LastDisconnect = info;
            RaiseDisconnected(info);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private void OnHandlerClosed(LinkConnection handler, LinkDisconnectInfo info)
    {
        // Ignore handlers that are not (or no longer) the current connection, e.g. a local DisconnectAsync.
        if (Interlocked.CompareExchange(ref _handler, null, handler) != handler) return;

        State = ConnectionState.Disconnected;
        LastDisconnect = info;
        RaiseDisconnected(info);
        _ = DisposeHandlerAsync(handler);
    }

    private async Task DisposeHandlerAsync(LinkConnection handler)
    {
        try
        {
            await handler.DisposeAsync();
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "Error releasing closed connection");
        }
    }

    /// <summary>Dispatch incoming calls on background tasks (now and after every reconnect).</summary>
    public void HandlePacketsAsync()
    {
        _continuous = true;
        _handler?.PollContinuously(this);
    }

    /// <summary>Dispatch incoming calls that have arrived so far on the calling thread.</summary>
    public void HandlePackets() => _handler?.Poll(this);

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _connectLock.Dispose();
    }

    public override string ToString()
        => $"{nameof(State)}: {State}, Address: {Address}";

    private sealed class NotConnectedStreamHandler : IStreamHandler
    {
        public static readonly NotConnectedStreamHandler Instance = new();

        public IRpcOutbound GetStreamFor<T>() where T : IRpcSystem
            => throw new RpcConnectionClosedException("Not connected.");

        public i64 SendBufferedBytes => 0;

        public void Poll(IRpcContext context)
        {
        }

        public void PollContinuously(IRpcContext context)
        {
        }
    }
}
