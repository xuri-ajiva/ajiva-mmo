using Common.Ecs;
using Common.Networking.AjivaQuic;
using Common.Rpc;
using Common.SpacialPartitioning;

namespace Server;

/// <summary>One player on a game server. Only touched under the world lock.</summary>
public class ConnectionContext(QServerConnection connection)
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

    public override string ToString() => $"Player {Connection.RemoteEndPoint}";
}
