using System.Net;
using System.Net.WebSockets;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Mux;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Transport.WebSocket;

/// <summary>
/// Link over WebSocket (<c>ws://</c> and <c>wss://</c>), multiplexing Link's streams via <see cref="LinkMuxConnection"/>.
/// Clients connect with <see cref="ClientWebSocket"/> (which uses the browser WebSocket API under WebAssembly).
/// Servers accept WebSockets through ASP.NET Core and wrap them with <see cref="Accept"/>.
/// </summary>
[ExcludeFromInterception]
public sealed class WebSocketTransport(string scheme) : ILinkTransport
{
    public const string PlainScheme = "ws";
    public const string SecureScheme = "wss";
    public const string SubProtocol = "ajiva-link";

    public string Scheme => scheme;

    public ValueTask<ILinkTransportListener> ListenAsync(IPEndPoint endPoint, CancellationToken token)
        => throw new NotSupportedException(
            "WebSocket listeners are hosted by ASP.NET Core. Accept the WebSocket there and call WebSocketTransport.Accept(...).");

    public async ValueTask<ILinkTransportConnection> ConnectAsync(Uri address, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.AddSubProtocol(SubProtocol);
            // Browser WebAssembly manages WebSocket keep-alive itself; setting KeepAliveInterval throws there.
            if (!OperatingSystem.IsBrowser())
                socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;

            await socket.ConnectAsync(address, token);
            return new LinkMuxConnection(new WebSocketDuplexStream(socket), isClient: true, LinkConnection.IdleTimeout);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Wraps a server-accepted <see cref="System.Net.WebSockets.WebSocket"/> as a Link transport connection.</summary>
    public static LinkMuxConnection Accept(
        System.Net.WebSockets.WebSocket socket,
        IPEndPoint? remoteEndPoint = null,
        IPEndPoint? localEndPoint = null,
        TimeSpan? idleTimeout = null)
        => new(new WebSocketDuplexStream(socket, localEndPoint, remoteEndPoint), isClient: false,
            idleTimeout ?? LinkConnection.IdleTimeout);
}

public static class WebSocketLinkBuilderExtensions
{
    /// <summary>Registers both <c>ws://</c> and <c>wss://</c> Link transports.</summary>
    public static LinkBuilder AddWebSocket(this LinkBuilder link)
        => link
            .AddTransport(new WebSocketTransport(WebSocketTransport.PlainScheme))
            .AddTransport(new WebSocketTransport(WebSocketTransport.SecureScheme));
}
