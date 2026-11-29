using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using Common.Networking.Link;
using Common.Networking.Quic;
using Common.Networking.Rpc;
using Common.Rpc;
using Interception;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;


namespace Common.Networking.AjivaQuic;

public interface QServerEventListener
{
    /// <summary>A client finished the RPC handshake. Always paired with exactly one <see cref="OnClientDisconnected"/>.</summary>
    void OnClientConnected(QuicListener server, QServerConnection connection);

    /// <summary>A connected client went away, for any reason (see <see cref="QServerConnection.LastDisconnect"/>).</summary>
    void OnClientDisconnected(QServerConnection connection);

    /// <summary>A connection attempt failed before the client was connected.</summary>
    void OnConnectionFailed(QuicListener server, IPEndPoint? connection, Exception exception);
}

public sealed class QServer(QuicListenerOptions options, IServiceProvider provider, ILogger<QServer> logger)
    : IAsyncDisposable, IQServer
{
    private QuicListener? _server;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<QServerConnection, byte> _connections = new();
    private readonly ConcurrentDictionary<Task, byte> _pendingAccepts = new();
    private Task? _listenTask;
    private i32 _disposed;
    public IPEndPoint? LocalEndPoint => _server?.LocalEndPoint;
    private readonly TaskCompletionSource _readyHandle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private QServerEventListener? _eventListener;

    private volatile bool _asyncPacketHandling = true;

    public void SendToAll(SerializedMessage message)
        => throw new NotSupportedException(
            "Raw message broadcast is not supported; call RPC proxies on GetConnections() instead.");

    [ExcludeFromInterception]
    public void Start(QServerEventListener eventListener)
    {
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

        await Task.WhenAll(_connections.Keys.Select(c => c.DisconnectAsync(QCloseCodes.ServerShutdown)));
        foreach (var connection in _connections.Keys)
            RemoveConnection(connection);

        if (_server is not null)
            await _server.DisposeAsync();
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
        foreach (var connection in _connections.Keys)
            connection.StreamHandler.Poll(connection);
    }

    /// <summary>New connections are only dispatched when <see cref="HandlePackets"/> is called.</summary>
    public void UseManualPacketHandling() => _asyncPacketHandling = false;

    private async Task RunListener()
    {
        try
        {
            _server = await QuicListener.ListenAsync(options, cancellationToken: _cts.Token);
            logger.LogInformation("Server started and listening for connections in {EntryPoint}",
                _server.LocalEndPoint);
            _readyHandle.TrySetResult();
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to start listener on {EndPoint}", options.ListenEndPoint);
            _readyHandle.TrySetException(e);
            return;
        }

        while (!_cts.IsCancellationRequested)
        {
            QuicConnection connection;
            try
            {
                connection = await _server.AcceptConnectionAsync(_cts.Token);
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
                // A single client failing the QUIC/TLS handshake must not stop the listener.
                logger.LogWarning(e, "Incoming connection failed during the QUIC handshake");
                NotifyFailed(null, e);
                continue;
            }

            // Run the RPC handshake off the accept loop so one slow client can't block everyone else.
            var accept = AcceptConnectionAsync(connection);
            _pendingAccepts.TryAdd(accept, 0);
            _ = accept.ContinueWith(t => _pendingAccepts.TryRemove(t, out _), TaskScheduler.Default);
        }
    }

    private async Task AcceptConnectionAsync(QuicConnection connection)
    {
        var endPoint = connection.RemoteEndPoint;
        logger.LogInformation("Connection accepted from {EndPoint}", endPoint);

        var registry = provider.GetRequiredService<RpcSystemRegistry>();
        var qConnection = new QServerConnection(connection, registry, logger, provider.CreateScope());
        qConnection.Disconnected += (c, _) => RemoveConnection((QServerConnection)c);

        try
        {
            await qConnection.InitAsync(_cts.Token);
        }
        catch (Exception e)
        {
            if (!_cts.IsCancellationRequested)
            {
                logger.LogWarning(e, "RPC handshake with {EndPoint} failed", endPoint);
                NotifyFailed(endPoint, e);
            }

            await qConnection.DisconnectAsync(QCloseCodes.HandshakeFailed);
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
                if (_asyncPacketHandling)
                    qConnection.StreamHandler.PollContinuously(qConnection);
                logger.LogInformation("Client {EndPoint} connected", endPoint);
                try
                {
                    _eventListener?.OnClientConnected(_server!, qConnection);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error in OnClientConnected for {EndPoint}", endPoint);
                }

                return;
            }
        }

        await qConnection.DisposeAsync();
    }

    private void NotifyFailed(IPEndPoint? endPoint, Exception exception)
    {
        try
        {
            if (_server is not null)
                _eventListener?.OnConnectionFailed(_server, endPoint, exception);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error in OnConnectionFailed");
        }
    }

    /// <summary>Forgets a connection, reports it as disconnected (once) and releases it.</summary>
    public void RemoveConnection(QServerConnection connection)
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

    private async Task ReleaseAsync(QServerConnection connection)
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

    public void SetEndpoint(IPEndPoint endPoint)
    {
        options.ListenEndPoint = endPoint;
    }

    /// <summary>Snapshot of the currently connected clients; safe to enumerate while clients come and go.</summary>
    public IEnumerable<QServerConnection> GetConnections() => _connections.Keys;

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
public sealed class QServerConnection : QClientBase, IAsyncDisposable, IDisposable
{
    private readonly QuicConnection _connection;
    private readonly IServiceScope _scope;
    private readonly LinkConnection _streamHandler;
    private i32 _disposed;

    internal QServerConnection(QuicConnection connection, RpcSystemRegistry registry, ILogger logger,
        IServiceScope scope) : base(registry, logger)
    {
        _connection = connection;
        _scope = scope;
        RemoteEndPoint = connection.RemoteEndPoint;
        _streamHandler = new LinkConnection(registry, logger);
        _streamHandler.Closed += info =>
        {
            LastDisconnect = info;
            State = ConnectionState.Disconnected;
            RaiseDisconnected(info);
        };
    }

    internal Lock EventLock { get; } = new();
    public override IStreamHandler StreamHandler => _streamHandler;
    public IPEndPoint RemoteEndPoint { get; }
    public LinkDisconnectInfo? LastDisconnect { get; private set; }
    public bool IsClosed => _streamHandler.IsClosed;

    /// <summary>Per-connection DI scope, disposed with the connection.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    internal async Task InitAsync(CancellationToken token)
    {
        State = ConnectionState.Connecting;
        await _streamHandler.InitAsync(new QuicTransportConnection(_connection), isClient: false, token);
        if (!_streamHandler.IsClosed)
            State = ConnectionState.Connected;
    }

    /// <summary>Closes this client's connection with <paramref name="errorCode"/> (e.g. <see cref="QCloseCodes.Kicked"/>).</summary>
    public Task DisconnectAsync(i64 errorCode = QCloseCodes.Normal)
    {
        if (State == ConnectionState.Connected)
            State = ConnectionState.Disconnecting;
        return _streamHandler.CloseAsync(errorCode);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _streamHandler.DisposeAsync();
        State = ConnectionState.Disconnected;
        _scope.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public override string ToString() => $"Client {RemoteEndPoint} ({State})";
}
