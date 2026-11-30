using System.Net;
using Common.Networking.Link;

namespace Server.Systems;

public partial class NetworkSystem : QServerEventListener
{
    /// <summary>The connection's player, created by whichever comes first: this event or the player's first call.</summary>
    private static ConnectionContext Player(LinkServerConnection connection, NServerEcs world, ILogger logger)
        => connection.Session(() => new ConnectionContext(connection, world, logger));

    public void OnClientConnected(LinkServer server, LinkServerConnection connection)
    {
        var context = Player(connection, world, logger);
        world.DoLocked(() => _connectionContexts[connection] = context);
        logger.LogInformation("Client connected: {Client} ({Access})", context, connection.Access);
    }

    public void OnClientDisconnected(LinkServerConnection connection)
    {
        logger.LogInformation("Client disconnected: {Client} ({Reason})", connection.RemoteEndPoint,
            connection.LastDisconnect);
        world.DoLocked(() =>
        {
            if (_connectionContexts.TryGetValue(connection, out var context))
                InternalRemovePlayer(context);
        });
    }

    public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception)
    {
        logger.LogWarning(exception, "Connection failed: {Client}", connection);
    }
}
