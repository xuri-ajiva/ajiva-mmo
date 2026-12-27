using Engine.Client.Core.Networking;

namespace Engine.Client.Browser;

/// <summary>
/// Rewrites raw game-server addresses returned by <see cref="Engine.Common.Core.Rpc.IGatewayClient.ServerList"/> (such as
/// <c>127.0.0.1:54321</c>) into WebSocket proxy URLs on the active <c>WebProxy</c> origin.
/// </summary>
internal sealed class BrowserProxyEndpointResolver : IGameServerEndpointResolver
{
    private volatile string _proxyOrigin = "ws://localhost:5280";

    /// <summary>Updates the proxy origin from a gateway URL such as <c>ws://localhost:5280/ws/gateway</c>.</summary>
    public void SetFromGatewayUrl(string gatewayUrl)
    {
        if (Uri.TryCreate(gatewayUrl, UriKind.Absolute, out var uri) && uri.Scheme is "ws" or "wss")
            _proxyOrigin = $"{uri.Scheme}://{uri.Authority}";
    }

    public string Resolve(string serverEndpoint)
    {
        if (serverEndpoint.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
            serverEndpoint.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            return serverEndpoint;

        return $"{_proxyOrigin}/ws/game?target={Uri.EscapeDataString(serverEndpoint)}";
    }
}
