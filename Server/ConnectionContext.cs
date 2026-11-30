using System.Numerics;
using Common.Ecs;
using Common.Networking.AjivaQuic;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.SpacialPartitioning;

namespace Server;

/// <summary>
/// One player on a game server, and that connection's implementation of the player systems (one object per
/// connection, see <see cref="Systems.NetworkSystem"/>). Calls are dispatched from the tick under the world lock, and
/// everything else only touches it under that lock too.
/// </summary>
public sealed class ConnectionContext(QServerConnection connection, NServerEcs world, ILogger logger)
    : IPlayerInput, ILatency
{
    public HashSet<ChunkCoord> LoadedChunks { get; } = [];
    public EntityId PrimaryEntity { get; set; } = EntityId.Invalid;

    /// <summary>
    /// The Position for the client, dictates which chunks are loaded around this position.
    /// </summary>
    public Position Position;

    public QServerConnection Connection { get; } = connection;

    public IWorldStream World { get; } = connection.GetProxy<IWorldStream>();
    public ILatencyClient Latency { get; } = connection.GetProxy<ILatencyClient>();

    public void Kick() => _ = Connection.DisconnectAsync(QCloseCodes.Kicked);

    public void Move(Position position, Rotation rotation)
    {
        // todo validation / anti-cheat
        Position.Value = position.Value;
        if (PrimaryEntity != EntityId.Invalid)
            UpdateEntity(PrimaryEntity, new Transform
                { Position = position.Value, Rotation = rotation.Value, Scale = Vector3.One });
    }

    public void Ping(i64 clientTimestamp)
    {
        try
        {
            Latency.Pong(clientTimestamp);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogDebug(e, "Could not answer ping from {Client}", this);
        }
    }

    private void UpdateEntity(EntityId entity, Transform transform)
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

    public override string ToString() => $"Player {Connection.RemoteEndPoint}";
}
