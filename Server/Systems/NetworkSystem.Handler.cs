using System.Net;
using Common.Networking.Link;
using Common.SpacialPartitioning;

namespace Server.Systems;

public partial class NetworkSystem : QServerEventListener
{
    /// <summary>The connection's player, created by whichever comes first: this event or the player's first call.</summary>
    private static ConnectionContext Player(LinkServerConnection connection, NServerEcs world, ServerId serverId, ILogger logger)
        => connection.Session(() => new ConnectionContext(connection, world, serverId, logger));

    public void OnClientConnected(LinkServer server, LinkServerConnection connection)
    {
        var context = Player(connection, world, config.Id, logger);
        _connectionChanges.Enqueue((connection, context));
        logger.LogInformation("Client connected: {Client} ({Access})", context, connection.Access);
    }

    public void OnClientDisconnected(LinkServerConnection connection)
    {
        logger.LogInformation("Client disconnected: {Client} ({Reason})", connection.RemoteEndPoint,
            connection.LastDisconnect);
        _connectionChanges.Enqueue((connection, null));
    }

    public void OnConnectionFailed(LinkServer server, IPEndPoint? connection, Exception exception)
    {
        logger.LogWarning(exception, "Connection failed: {Client}", connection);
    }
}
