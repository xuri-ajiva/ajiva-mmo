using System.Net;
using System.Numerics;
using Common.Ecs;
using Common.Networking;
using Common.Networking.AjivaQuic;
using Common.Networking.Rpc;
using Common.Rpc;

namespace Server.Systems;

public partial class NetworkSystem : IPlayerInput, ILatency, QServerEventListener
{
    public void Move(IRpcContext context, Position position, Rotation rotation)
    {
        if (!_connectionContexts.TryGetValue((QServerConnection)context, out var player)) return;

        // todo validation / anti-cheat
        player.Position.Value = position.Value;
        if (player.PrimaryEntity != EntityId.Invalid)
            HandleEntityUpdate(player.PrimaryEntity, new Transform
                { Position = position.Value, Rotation = rotation.Value, Scale = Vector3.One });
    }

    public void Ping(IRpcContext context, i64 clientTimestamp)
    {
        if (!_connectionContexts.TryGetValue((QServerConnection)context, out var player)) return;
        try
        {
            player.Latency.Pong(clientTimestamp);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogDebug(e, "Could not answer ping from {Client}", player);
        }
    }

    public void HandleEntityUpdate(EntityId entity, Transform transform)
    {
        if (!world.Position.Has(entity)) return;
        world.Position.Update(entity).Value = transform.Position;
        world.Rotation.Update(entity).Value = transform.Rotation;
        world.Scale.Update(entity).Value = transform.Scale;

        if (world.Spacial.TryGet(entity, out var spacialData))
        {
            world.Grid.GetChunkData(spacialData.CurrentChunk).MarkDirty();
        }
    }

    public void OnClientConnected(QServer server, QServerConnection connection)
    {
        var context = new ConnectionContext(connection);
        world.DoLocked(() => _connectionContexts[connection] = context);
        logger.LogInformation("Client connected: {Client} ({Access})", context, connection.Access);
    }

    public void OnClientDisconnected(QServerConnection connection)
    {
        logger.LogInformation("Client disconnected: {Client} ({Reason})", connection.RemoteEndPoint,
            connection.LastDisconnect);
        world.DoLocked(() =>
        {
            if (_connectionContexts.TryGetValue(connection, out var context))
                InternalRemovePlayer(context);
        });
    }

    public void OnConnectionFailed(QServer server, IPEndPoint? connection, Exception exception)
    {
        logger.LogWarning(exception, "Connection failed: {Client}", connection);
    }
}
