using Common.Ecs;
using Common.Networking.Link;
using Common.Networking.Rpc;
using Common.Rpc;
using Common.SpacialPartitioning;

namespace Server;

/// <summary>
/// One player on a game server, and that connection's implementation of the player systems (one object per
/// connection, see <see cref="Systems.NetworkSystem"/>). Calls are dispatched from the tick under the world lock, and
/// everything else only touches it under that lock too.
/// </summary>
public sealed class ConnectionContext(LinkServerConnection connection, NServerEcs world, ILogger logger)
    : IPlayerInput, ILatency
{
    /// <summary>The chunks the client has, each with the world version it has seen; see <see cref="Systems.ChunkSystem"/>.</summary>
    public Dictionary<ChunkCoord, u32> SeenChunks { get; } = [];
    public EntityId PrimaryEntity { get; set; } = EntityId.Invalid;

    /// <summary>
    /// The Position for the client, dictates which chunks are loaded around this position.
    /// </summary>
    public Position Position;

    public LinkServerConnection Connection { get; } = connection;

    public IWorldStream World { get; } = connection.GetProxy<IWorldStream>();
    public ILatencyClient Latency { get; } = connection.GetProxy<ILatencyClient>();

    public void Kick() => _ = Connection.DisconnectAsync(LinkCodes.Kicked);

    public void Move(Position position, Rotation rotation)
    {
        // todo validation / anti-cheat
        Position.Value = position.Value;
        if (!world.IsAlive(PrimaryEntity)) return;
        world.Position.Edit(PrimaryEntity).Value = position.Value;
        world.Rotation.Edit(PrimaryEntity).Value = rotation.Value;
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

    public override string ToString() => $"Player {Connection.RemoteEndPoint}";
}
