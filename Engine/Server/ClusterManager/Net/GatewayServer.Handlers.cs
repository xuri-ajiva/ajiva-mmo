using System.Net;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.Systems;

namespace Engine.Server.ClusterManager.Net;

public partial class GatewayServer
{
    /// <summary>
    /// Guards <see cref="_joined"/> and orders server-list sends, so a client never gets an older list after a
    /// newer one.
    /// </summary>
    private readonly Lock _sendLock = new();

    private readonly Dictionary<LinkServerConnection, Guid> _joined = [];
    private string _level = configuration.Level;

    /// <summary>Needs no lock: it only reads the clock and the cluster's fixed tick schedule.</summary>
    public void RequestSample(i64 clientSentNs)
    {
        var managerNs = LocalClock.NowNs();
        var connection = RpcContext.CurrentAs<LinkServerConnection>();
        try
        {
            connection.GetProxy<IGatewayClockClient>().Sample(clientSentNs, managerNs,
                LocalClock.ToNs(Cluster.TickZeroTimestamp), (i64)configuration.TickInterval.TotalNanoseconds);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogDebug(e, "Could not answer a clock sample from {EndPoint}", connection.RemoteEndPoint);
        }
    }

    public void Join(Guid clientId)
    {
        var connection = RpcContext.CurrentAs<LinkServerConnection>();
        lock (_sendLock)
        {
            // OnClientDisconnected may already have run; IsClosed is set before it does.
            if (connection.IsClosed) return;
            _joined[connection] = clientId;
            metrics.GatewayJoined();
            logger.LogInformation("Client {ClientId} joined from {EndPoint}", clientId, connection.RemoteEndPoint);
            TrySend(connection, client =>
            {
                client.LoadLevel(_level, _gridInfo, configuration.WorldSeed);
                client.ServerList(Cluster.FindGameServers());
            });
        }
    }

    public void BroadcastLevel(string level)
    {
        lock (_sendLock)
        {
            _level = level;
            foreach (var connection in _joined.Keys.ToArray()) // TrySend may remove
                TrySend(connection, client => client.LoadLevel(level, _gridInfo, configuration.WorldSeed));
        }
    }

    public void NotifyServerListUpdated()
    {
        lock (_sendLock)
        {
            var servers = Cluster.FindGameServers();
            foreach (var connection in _joined.Keys.ToArray()) // TrySend may remove
                TrySend(connection, client => client.ServerList(servers));
        }
    }

    private void TrySend(LinkServerConnection connection, Action<IGatewayClient> send)
    {
        try
        {
            send(connection.GetProxy<IGatewayClient>());
        }
        catch (RpcConnectionClosedException)
        {
            // Going away; OnClientDisconnected forgets it.
        }
        catch (RpcSystemNotAvailableException e)
        {
            logger.LogWarning(e, "Client {EndPoint} joined but doesn't implement {System}; disconnecting it",
                connection.RemoteEndPoint, nameof(IGatewayClient));
            _joined.Remove(connection);
            _ = connection.DisconnectAsync(LinkCodes.ProtocolError);
        }
    }

    public void OnClientConnected(LinkServer server, LinkServerConnection connection)
    {
        logger.LogInformation("Client connected from {EndPoint} ({Access})", connection.RemoteEndPoint, connection.Access);
    }

    public void OnClientDisconnected(LinkServerConnection connection)
    {
        lock (_sendLock)
            _joined.Remove(connection);
        logger.LogInformation("Client disconnected from {EndPoint} ({Reason})", connection.RemoteEndPoint,
            connection.LastDisconnect);
    }

    public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception)
    {
        logger.LogWarning(exception, "Connection failed: {RemoteEndPoint}", connection);
    }
}
