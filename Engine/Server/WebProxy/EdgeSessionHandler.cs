using System.Net;
using System.Net.WebSockets;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Transport.WebSocket;

namespace Engine.Server.WebProxy;

/// <summary>
/// Handles one accepted client WebSocket session on the edge proxy.
/// </summary>
/// <remarks>
/// Forward reference for a smart fan-out proxy:
/// Currently implemented by <see cref="PassthroughEdgeSessionHandler"/>, which bridges each client WebSocket directly
/// to an upstream Link server via <see cref="LinkTransportBridge"/>.
/// To upgrade this proxy into a smart edge/replication node later (pulling chunk updates once per worker, buffering
/// chunk baselines/deltas, and fanning out via <see cref="Engine.Common.Core.Networking.Rpc.RpcCallBuffer{TSystem}"/> to all clients connected to this
/// proxy), swap or extend this handler to terminate client connections in a <see cref="LinkServer"/> via
/// <see cref="LinkServer.AddConnectionAsync"/> instead of calling <see cref="LinkTransportBridge.RunAsync"/>.
/// Multiple proxy instances can then sit behind DNS round-robin / anycast while sharing the same client contract.
/// </remarks>
public interface IEdgeSessionHandler
{
    i32 ActiveSessions { get; }

    Task HandleAsync(WebSocket clientSocket, Uri upstreamAddress, IPEndPoint? remoteEndPoint, IPEndPoint? localEndPoint,
        CancellationToken cancellationToken);
}

/// <summary>
/// Thin passthrough edge handler: bridges a client's WebSocket <see cref="Engine.Common.Core.Networking.Link.Mux.LinkMuxConnection"/>
/// directly to an upstream QUIC (or other Link) server without deserializing RPC payloads.
/// </summary>
public sealed class PassthroughEdgeSessionHandler(
    LinkTransports transports,
    ILogger<PassthroughEdgeSessionHandler> logger) : IEdgeSessionHandler
{
    private i32 _activeSessions;

    public i32 ActiveSessions => Volatile.Read(ref _activeSessions);

    public async Task HandleAsync(
        WebSocket clientSocket,
        Uri upstreamAddress,
        IPEndPoint? remoteEndPoint,
        IPEndPoint? localEndPoint,
        CancellationToken cancellationToken)
    {
        var transport = transports.Get(upstreamAddress.Scheme);
        ILinkTransportConnection backend;
        try
        {
            backend = await transport.ConnectAsync(upstreamAddress, cancellationToken);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Failed to connect upstream {Upstream} for WebSocket client {Remote}",
                upstreamAddress, remoteEndPoint);
            if (clientSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await clientSocket.CloseAsync(WebSocketCloseStatus.EndpointUnavailable,
                    $"Upstream {upstreamAddress} unreachable", CancellationToken.None);
            }

            clientSocket.Dispose();
            return;
        }

        var frontend = WebSocketTransport.Accept(clientSocket, remoteEndPoint, localEndPoint);
        Interlocked.Increment(ref _activeSessions);
        logger.LogInformation("Bridging WebSocket {Remote} <-> {Upstream} (active: {Active})",
            remoteEndPoint, upstreamAddress, ActiveSessions);
        try
        {
            await LinkTransportBridge.RunAsync(frontend, backend, logger, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _activeSessions);
            logger.LogInformation("Closed bridge WebSocket {Remote} <-> {Upstream} (active: {Active})",
                remoteEndPoint, upstreamAddress, ActiveSessions);
        }
    }
}
