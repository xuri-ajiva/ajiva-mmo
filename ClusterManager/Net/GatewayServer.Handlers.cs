using System.Net;
using Common.Networking.AjivaQuic;
using Common.Networking.Rpc;
using Common.Rpc;

namespace ClusterManager.Net;

public partial class GatewayServer
{
    /// <summary>
    /// Guards <see cref="_joined"/> and orders server-list sends, so a client never gets an older list after a
    /// newer one.
    /// </summary>
    private readonly Lock _sendLock = new();

    private readonly Dictionary<QServerConnection, Guid> _joined = [];

    public void Join(IRpcContext context, Guid clientId)
    {
        var connection = (QServerConnection)context;
        lock (_sendLock)
        {
            // OnClientDisconnected may already have run; IsClosed is set before it does.
            if (connection.IsClosed) return;
            _joined[connection] = clientId;
            logger.LogInformation("Client {ClientId} joined from {EndPoint}", clientId, connection.RemoteEndPoint);
            TrySend(connection, client =>
            {
                client.LoadLevel(LevelName, _gridInfo);
                client.ServerList(Cluster.FindGameServers());
            });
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

    private void TrySend(QServerConnection connection, Action<IGatewayClient> send)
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
            _ = connection.DisconnectAsync(QCloseCodes.ProtocolError);
        }
    }

    public void OnClientConnected(QServer server, QServerConnection connection)
    {
        logger.LogInformation("Client connected from {EndPoint} ({Access})", connection.RemoteEndPoint, connection.Access);
    }

    public void OnClientDisconnected(QServerConnection connection)
    {
        lock (_sendLock)
            _joined.Remove(connection);
        logger.LogInformation("Client disconnected from {EndPoint} ({Reason})", connection.RemoteEndPoint,
            connection.LastDisconnect);
    }

    public void OnConnectionFailed(QServer server, IPEndPoint? connection, Exception exception)
    {
        logger.LogWarning(exception, "Connection failed: {RemoteEndPoint}", connection);
    }
}
