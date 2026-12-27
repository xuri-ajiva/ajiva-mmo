using System.Collections.Concurrent;
using System.Net;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Interception;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Networking.Link;

public interface QServerEventListener
{
    /// <summary>A client finished the RPC handshake. Always paired with exactly one <see cref="OnClientDisconnected"/>.</summary>
    void OnClientConnected(LinkServer server, LinkServerConnection connection);

    /// <summary>A connected client went away, for any reason (see <see cref="LinkServerConnection.LastDisconnect"/>).</summary>
    void OnClientDisconnected(LinkServerConnection connection);

    /// <summary>A connection attempt failed before the client was connected.</summary>
    void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception);
}

public sealed class LinkServer(ILinkTransport transport, IPEndPoint endPoint, IServiceProvider provider,
    ILogger<LinkServer> logger) : IAsyncDisposable
{
    private IPEndPoint _endPoint = endPoint;
    private ILinkTransportListener? _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<LinkServerConnection, byte> _connections = new();
    private readonly ConcurrentDictionary<Task, byte> _pendingAccepts = new();
    private Task? _listenTask;
    private i32 _disposed;
    public IPEndPoint? LocalEndPoint => _listener?.LocalEndPoint;
    private readonly TaskCompletionSource _readyHandle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private QServerEventListener? _eventListener;

    private volatile bool _asyncPacketHandling = true;

    /// <summary>Connections that received something since they were polled.</summary>
    private readonly ConcurrentQueue<LinkServerConnection> _arrived = new();

    private readonly Lock _accessLock = new();
    private readonly List<(IRpcSystemDescriptor Descriptor, LinkRole Roles, bool Gated,
        Func<LinkServerConnection, IRpcSystem>? PerConnection)> _toServe = [];
    private readonly List<(IRpcSystemDescriptor Descriptor, LinkRole Roles)> _toCall = [];
    private ILinkAccessPolicy? _policy;
    private LinkServerAccess? _access;

    /// <summary>
    /// Offers <typeparamref name="TSystem"/> to peers holding any of <paramref name="roles"/>. The implementation is
    /// resolved from the provider this server was created with, when it starts: a singleton from
    /// <c>AddAsRpcSystem</c>, or a scoped registration for a server created from a scope (a game server instance).
    /// A server offers nothing it doesn't serve. Configure before <see cref="Start"/>.
    /// </summary>
    public LinkServer Serve<TSystem>(LinkRole roles) where TSystem : IRpcSystem => Serve<TSystem>(roles, false, null);

    /// <summary>
    /// Offers <typeparamref name="TSystem"/> with one implementation per connection. <paramref name="create"/> runs
    /// once per connection, on a network thread, when the peer first uses the system; keep it cheap. To share one
    /// object between several systems of a connection, return <see cref="LinkServerConnection.Session{T}"/>. The object
    /// is not disposed by the server unless it comes from <see cref="LinkServerConnection.Session{T}"/>.
    /// </summary>
    public LinkServer Serve<TSystem>(LinkRole roles, Func<LinkServerConnection, TSystem> create) where TSystem : IRpcSystem
        => Serve<TSystem>(roles, false, connection => create(connection));

    /// <summary>
    /// Like <see cref="Serve{TSystem}(LinkRole)"/>, but a peer also needs a token that grants <typeparamref name="TSystem"/>.
    /// </summary>
    public LinkServer ServeGated<TSystem>(LinkRole roles) where TSystem : IRpcSystem => Serve<TSystem>(roles, true, null);

    /// <summary>Like <see cref="Serve{TSystem}(LinkRole, Func{LinkServerConnection, TSystem})"/>, but token-gated.</summary>
    public LinkServer ServeGated<TSystem>(LinkRole roles, Func<LinkServerConnection, TSystem> create) where TSystem : IRpcSystem
        => Serve<TSystem>(roles, true, connection => create(connection));

    /// <summary>
    /// This server calls <typeparamref name="TSystem"/> (a callback the peer implements) on peers holding any of
    /// <paramref name="roles"/>. A peer's implementation is only mapped for systems its server calls on it, and the
    /// server warns when a peer lacks one it should have. The process needs the system's proxy
    /// (<c>Add{Name}Proxy()</c>). Configure before <see cref="Start"/>.
    /// </summary>
    public LinkServer Calls<TSystem>(LinkRole roles) where TSystem : IRpcSystem
    {
        var descriptor = RpcSystemDescriptors.Get<TSystem>();
        lock (_accessLock)
        {
            ThrowIfAccessFrozen();
            if (_toCall.Any(s => s.Descriptor.SystemId == descriptor.SystemId))
                throw new InvalidOperationException($"RPC system '{descriptor.SystemType}' is already called.");
            _toCall.Add((descriptor, roles));
        }

        return this;
    }

    /// <summary>Replaces the process-wide <see cref="ILinkAccessPolicy"/> for this server. Configure before <see cref="Start"/>.</summary>
    public LinkServer UseAccessPolicy(ILinkAccessPolicy policy)
    {
        lock (_accessLock)
        {
            ThrowIfAccessFrozen();
            _policy = policy;
        }

        return this;
    }

    private LinkServer Serve<TSystem>(LinkRole roles, bool gated, Func<LinkServerConnection, IRpcSystem>? perConnection)
        where TSystem : IRpcSystem
    {
        var descriptor = RpcSystemDescriptors.Get<TSystem>();
        lock (_accessLock)
        {
            ThrowIfAccessFrozen();
            if (_toServe.Any(s => s.Descriptor.SystemId == descriptor.SystemId))
                throw new InvalidOperationException($"RPC system '{descriptor.SystemType}' is already served.");
            _toServe.Add((descriptor, roles, gated, perConnection));
        }

        return this;
    }

    private void ThrowIfAccessFrozen()
    {
        if (_access is not null)
            throw new InvalidOperationException("Served systems and the access policy are fixed once the server accepts connections.");
    }

    /// <summary>Fixes what this server serves, the first time a connection could arrive.</summary>
    private LinkServerAccess FreezeAccess()
    {
        lock (_accessLock)
        {
            if (_access is not null) return _access;

            var served = new LinkServedSystems();
            foreach (var (descriptor, roles, gated, perConnection) in _toServe)
            {
                if (perConnection is not null)
                {
                    // Only QServerConnections own a server-side LinkConnection.
                    served.AddPerConnection(descriptor, roles, gated,
                        connection => perConnection((LinkServerConnection)connection));
                    continue;
                }

                if (provider.GetService(descriptor.SystemType) is not IRpcSystem implementation)
                    throw new InvalidOperationException(
                        $"Server serves RPC system '{descriptor.SystemType}', but its service provider has no implementation. " +
                        "Register it with AddAsRpcSystem, or as a scoped service for a server created from a scope.");
                served.Add(descriptor.SystemId, roles, gated, new RpcImplementationRegistration(descriptor, implementation));
            }

            var registry = provider.GetRequiredService<RpcSystemRegistry>();
            var called = new LinkCalledSystems();
            foreach (var (descriptor, roles) in _toCall)
            {
                if (!registry.HasProxy(descriptor.SystemId))
                    throw new InvalidOperationException(
                        $"Server calls RPC system '{descriptor.SystemType}', but the process has no proxy for it. " +
                        "Register it with the generated Add{Name}Proxy().");
                called.Add(descriptor.SystemId, roles);
            }

            _access = new LinkServerAccess(served, called,
                _policy ?? provider.GetRequiredService<ILinkAccessPolicy>(),
                provider.GetRequiredService<ILinkTokenValidator>());
            return _access;
        }
    }

    [ExcludeFromInterception]
    public void Start(QServerEventListener eventListener)
    {
        FreezeAccess();
        _eventListener = eventListener;
        _listenTask = RunListener();
    }

    /// <summary>Stops listening, closes every connection (telling clients the server shut down) and releases everything.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _cts.CancelAsync();
        if (_listenTask is not null)
            await _listenTask;
        await Task.WhenAll(_pendingAccepts.Keys);

        await Task.WhenAll(_connections.Keys.Select(c => c.DisconnectAsync(LinkCodes.ServerShutdown)));
        foreach (var connection in _connections.Keys)
            RemoveConnection(connection);

        if (_listener is not null)
            await _listener.DisposeAsync();
        _arrived.Clear();
        _cts.Dispose();
    }

    /// <summary>Dispatch incoming calls on background tasks, for current and future connections. This is the default.</summary>
    public void HandlePacketsAsync()
    {
        _asyncPacketHandling = true;
        foreach (var connection in _connections.Keys)
            connection.StreamHandler.PollContinuously(connection);
    }

    /// <summary>
    /// Dispatch calls that have arrived so far on the calling thread. Only has an effect for connections that
    /// are not already dispatched continuously, so call <see cref="UseManualPacketHandling"/> before <see cref="Start"/>.
    /// </summary>
    public void HandlePackets()
    {
        // What arrives meanwhile may wait for the next call, or this could go on forever.
        for (var i = _arrived.Count; i > 0 && _arrived.TryDequeue(out var connection); i--)
        {
            connection.Link.TakeArrival();
            if (!connection.IsClosed) connection.Link.Poll(connection);
        }
    }

    /// <summary><see cref="HandlePackets"/> dispatches, so it has to be told what to poll.</summary>
    internal bool PollsConnections => !_asyncPacketHandling;

    internal void HasArrived(LinkServerConnection connection) => _arrived.Enqueue(connection);

    /// <summary>
    /// Most thread pool threads that send at the end of a batch. More make it shorter, but cost more in total. One is
    /// enough for some dozen clients, whatever this is.
    /// </summary>
    public i32 SendWorkers
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            field = value;
        }
    } = DefaultSendWorkers;

    public static i32 DefaultSendWorkers { get; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

    internal LinkSendBatch SendBatch { get; } = new();

    /// <summary>
    /// From now on the calls that this thread makes to the server's clients wait for <see cref="EndSendBatch"/>, so that
    /// everything a tick has for a client leaves together. <see cref="Engine.Common.Core.Systems.LoopThreads"/> passes this on to
    /// the threads that help it. Calls from other threads go out at once. One thread at a time can have a batch.
    /// </summary>
    public void BeginSendBatch() => LinkSendBatch.Current = SendBatch;

    /// <summary>
    /// Ends <see cref="BeginSendBatch"/> and has background threads send what waited. First waits until the batch before
    /// is with the transport, so sending is never more than one batch behind. Call it without holding locks.
    /// </summary>
    public void EndSendBatch()
    {
        LinkSendBatch.Current = null;
        SendBatch.Send(SendWorkers);
    }

    /// <summary>New connections are only dispatched when <see cref="HandlePackets"/> is called.</summary>
    public void UseManualPacketHandling() => _asyncPacketHandling = false;

    private async Task RunListener()
    {
        try
        {
            _listener = await transport.ListenAsync(_endPoint, _cts.Token);
            logger.LogInformation("Server started and listening for {Scheme} connections on {EntryPoint}",
                transport.Scheme, _listener.LocalEndPoint);
            _readyHandle.TrySetResult();
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to start {Scheme} listener on {EndPoint}", transport.Scheme, _endPoint);
            _readyHandle.TrySetException(e);
            return;
        }

        while (!_cts.IsCancellationRequested)
        {
            ILinkTransportConnection connection;
            try
            {
                connection = await _listener.AcceptAsync(_cts.Token);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // A single client failing the transport handshake (for example TLS) must not stop the listener.
                logger.LogWarning(e, "Incoming {Scheme} connection failed during the transport handshake", transport.Scheme);
                NotifyFailed(null, e);
                continue;
            }

            // Off the accept loop, so one slow client can't block everyone else.
            _ = AddConnectionAsync(connection);
        }
    }

    /// <summary>
    /// Runs the RPC handshake on a connection and, if it succeeds, adds it to this server. The listener uses this
    /// for every accepted connection; connections accepted elsewhere (for example a WebSocket accepted by ASP.NET
    /// Core) are handed in the same way. The server owns <paramref name="connection"/> from then on. Completes
    /// when the client is connected or has been rejected.
    /// </summary>
    public Task AddConnectionAsync(ILinkTransportConnection connection)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            _ = connection.DisposeAsync();
            throw new ObjectDisposedException(nameof(LinkServer));
        }

        LinkServerAccess access;
        try
        {
            access = FreezeAccess();
        }
        catch
        {
            _ = connection.DisposeAsync();
            throw;
        }

        var accept = AcceptConnectionAsync(connection, access);
        _pendingAccepts.TryAdd(accept, 0);
        _ = accept.ContinueWith(t => _pendingAccepts.TryRemove(t, out _), TaskScheduler.Default);
        return accept;
    }

    private async Task AcceptConnectionAsync(ILinkTransportConnection connection, LinkServerAccess access)
    {
        var endPoint = connection.RemoteEndPoint;
        logger.LogInformation("Connection accepted from {EndPoint}", endPoint);

        var registry = provider.GetRequiredService<RpcSystemRegistry>();
        var qConnection = new LinkServerConnection(connection, registry, logger, provider.CreateScope(),
            transport.Scheme, provider.GetRequiredService<LinkMetrics>(), provider.GetService<Instrumentation>());
        qConnection.Disconnected += (c, _) => RemoveConnection((LinkServerConnection)c);

        try
        {
            await qConnection.InitAsync(access, _cts.Token);
        }
        catch (Exception e)
        {
            if (!_cts.IsCancellationRequested)
            {
                logger.LogWarning(e, "RPC handshake with {EndPoint} failed", endPoint);
                NotifyFailed(endPoint, e);
            }

            await qConnection.DisconnectAsync(LinkCodes.HandshakeFailed);
            await qConnection.DisposeAsync();
            return;
        }

        lock (qConnection.EventLock)
        {
            if (qConnection.IsClosed || _cts.IsCancellationRequested)
            {
                // Dropped right after the handshake: never reported as connected.
            }
            else
            {
                _connections.TryAdd(qConnection, 0);
                logger.LogInformation("Client {EndPoint} connected", endPoint);
                try
                {
                    _eventListener?.OnClientConnected(this, qConnection);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error in OnClientConnected for {EndPoint}", endPoint);
                }

                // After OnClientConnected, so the listener knows the connection before its first call is dispatched.
                qConnection.Link.AttachServer(this, qConnection);
                if (_asyncPacketHandling)
                    qConnection.StreamHandler.PollContinuously(qConnection);
                return;
            }
        }

        await qConnection.DisposeAsync();
    }

    private void NotifyFailed(IPEndPoint? endPoint, Exception exception)
    {
        try
        {
            _eventListener?.OnConnectionFailed(this, endPoint, exception);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error in OnConnectionFailed");
        }
    }

    /// <summary>Forgets a connection, reports it as disconnected (once) and releases it.</summary>
    public void RemoveConnection(LinkServerConnection connection)
    {
        bool removed;
        lock (connection.EventLock)
        {
            removed = _connections.TryRemove(connection, out _);
            if (removed)
            {
                logger.LogInformation("Client {EndPoint} disconnected: {Reason}", connection.RemoteEndPoint,
                    connection.LastDisconnect);
                try
                {
                    _eventListener?.OnClientDisconnected(connection);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error in OnClientDisconnected for {EndPoint}", connection.RemoteEndPoint);
                }
            }
        }

        if (removed)
            _ = ReleaseAsync(connection);
    }

    private async Task ReleaseAsync(LinkServerConnection connection)
    {
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Error releasing connection {EndPoint}", connection.RemoteEndPoint);
        }
    }

    /// <summary>Stops accepting new connections; existing ones stay open.</summary>
    public void Stop()
    {
        _cts.Cancel();
    }

    /// <summary>Changes where <see cref="Start"/> listens. Has no effect once the server is started.</summary>
    public void SetEndpoint(IPEndPoint endPoint)
    {
        _endPoint = endPoint;
    }

    /// <summary>Snapshot of the currently connected clients; safe to enumerate while clients come and go.</summary>
    public IEnumerable<LinkServerConnection> GetConnections() => _connections.Keys;

    public async Task WaitForReady()
    {
        await _readyHandle.Task;
    }

    public async Task WaitForShutdown()
    {
        while (!_cts.IsCancellationRequested)
        {
            await Task.Delay(100, cancellationToken: _cts.Token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (_listenTask is not null)
            await _listenTask;
    }
}

/// <summary>One connected client, as seen by the server.</summary>
public sealed class LinkServerConnection : LinkPeer, IAsyncDisposable, IDisposable
{
    private readonly ILinkTransportConnection _connection;
    private readonly IServiceScope _scope;
    private readonly LinkConnection _streamHandler;
    private i32 _disposed;

    internal LinkServerConnection(ILinkTransportConnection connection, RpcSystemRegistry registry, ILogger logger,
        IServiceScope scope, string transport, LinkMetrics metrics, Instrumentation? instrumentation)
        : base(registry, logger)
    {
        _connection = connection;
        _scope = scope;
        RemoteEndPoint = connection.RemoteEndPoint;
        _streamHandler = new LinkConnection(registry, logger, this, transport, metrics, instrumentation);
        _streamHandler.Closed += info =>
        {
            LastDisconnect = info;
            State = ConnectionState.Disconnected;
            RaiseDisconnected(info);
        };
    }

    internal Lock EventLock { get; } = new();
    public override IStreamHandler StreamHandler => _streamHandler;
    internal LinkConnection Link => _streamHandler;
    public IPEndPoint? RemoteEndPoint { get; }
    public LinkDisconnectInfo? LastDisconnect { get; private set; }
    public bool IsClosed => _streamHandler.IsClosed;

    /// <summary>The roles and grants this server's access policy gave the client. Set once connected.</summary>
    public LinkAccess Access => _streamHandler.PeerAccess ?? throw new InvalidOperationException("The handshake has not completed.");

    /// <summary>Per-connection DI scope, disposed with the connection.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    private readonly Lock _sessionLock = new();
    private readonly Dictionary<Type, object> _sessions = [];

    /// <summary>
    /// This connection's <typeparamref name="T"/>, created by <paramref name="create"/> on first use. Lets one object
    /// implement several per-connection systems (see <see cref="LinkServer.Serve{TSystem}(Engine.Common.Core.Networking.Link.Auth.LinkRole,System.Func{Engine.Common.Core.Networking.Link.LinkServerConnection,TSystem})"/>)
    /// and be reached from connection events. Disposed after the connection is released, if it is disposable.
    /// Thread-safe; <paramref name="create"/> runs at most once per type.
    /// </summary>
    public T Session<T>(Func<T> create) where T : class
    {
        lock (_sessionLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_sessions.TryGetValue(typeof(T), out var existing))
                return (T)existing;
            var session = create();
            _sessions[typeof(T)] = session;
            return session;
        }
    }

    internal async Task InitAsync(LinkServerAccess access, CancellationToken token)
    {
        State = ConnectionState.Connecting;
        await _streamHandler.InitServerAsync(_connection, access, token);
        if (!_streamHandler.IsClosed)
            State = ConnectionState.Connected;
    }

    /// <summary>Closes this client's connection with <paramref name="errorCode"/> (e.g. <see cref="LinkCodes.Kicked"/>).</summary>
    public Task DisconnectAsync(i64 errorCode = LinkCodes.Normal)
    {
        if (State == ConnectionState.Connected)
            State = ConnectionState.Disconnecting;
        return _streamHandler.CloseAsync(errorCode);
    }

    public async ValueTask DisposeAsync()
    {
        object[] sessions;
        lock (_sessionLock)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            sessions = [.. _sessions.Values];
            _sessions.Clear();
        }

        await _streamHandler.DisposeAsync();
        State = ConnectionState.Disconnected;
        foreach (var session in sessions)
        {
            try
            {
                if (session is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
                else if (session is IDisposable disposable) disposable.Dispose();
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Disposing session {Session} of {RemoteEndPoint} failed", session.GetType().Name,
                    RemoteEndPoint);
            }
        }

        _scope.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public override string ToString() => $"Client {RemoteEndPoint} ({State})";
}
