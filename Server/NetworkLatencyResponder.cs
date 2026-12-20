using Common.Networking.Link;
using Common.Networking.Rpc;
using Common.Rpc;

namespace Server;

/// <summary>
/// One connection's <see cref="INetworkLatency"/>: answers on a network thread as the ping arrives, so it touches
/// nothing the tick owns.
/// </summary>
public sealed class NetworkLatencyResponder(LinkServerConnection connection, ILogger logger) : INetworkLatency
{
    private readonly INetworkLatencyClient _client = connection.GetProxy<INetworkLatencyClient>();

    public void Ping(i64 clientTimestamp)
    {
        try
        {
            _client.Pong(clientTimestamp);
        }
        catch (RpcException e) when (e is RpcConnectionClosedException or RpcSystemNotAvailableException)
        {
            logger.LogDebug(e, "Could not answer network ping from {Client}", connection.RemoteEndPoint);
        }
    }
}
