using System.Net;
using Engine.Common.Core.Networking.Replay;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Networking.Link;

/// <summary>Creates servers and clients on the transport an address or scheme names (QUIC unless stated).</summary>
public class LinkEndpointFactory(LinkTransports transports, IServiceProvider provider)
{
    /// <param name="services">
    /// Where the server resolves the systems it serves and its connections' scopes; the root provider if <c>null</c>.
    /// Pass a scope's provider for a server that belongs to that scope.
    /// </param>
    public LinkServer CreateServer(i32 port, IServiceProvider? services = null)
        => CreateServer(new IPEndPoint(IPAddress.Any, port), services: services);

    /// <param name="endPoint">Where to listen; <c>null</c> listens on every interface on a free port.</param>
    /// <param name="scheme">The transport, see <see cref="LinkTransports"/>.</param>
    /// <param name="services">As in <see cref="CreateServer(i32, IServiceProvider?)"/>.</param>
    public LinkServer CreateServer(IPEndPoint? endPoint, string scheme = LinkTransports.DefaultScheme,
        IServiceProvider? services = null)
    {
        services ??= provider;
        return new(transports.Get(scheme), endPoint ?? new IPEndPoint(IPAddress.IPv6Any, 0), services,
            services.GetRequiredService<ILogger<LinkServer>>());
    }

    public LinkClient CreateClient(IPEndPoint? endPoint = null)
        => CreateClient(endPoint is null ? null : LinkAddress.From(LinkTransports.DefaultScheme, endPoint));

    /// <param name="address">The default address for <see cref="LinkClient.ConnectAsync"/>; see <see cref="LinkAddress"/>.</param>
    public LinkClient CreateClient(Uri? address)
        => new(transports, address, provider.GetRequiredService<RpcSystemRegistry>(),
            provider.GetRequiredService<LinkMetrics>(), provider.GetRequiredService<ILogger<LinkClient>>());

    /// <summary>Reads a recording to play into this process's implementations; see <see cref="LinkReplay"/>.</summary>
    /// <exception cref="InvalidDataException">Not a recording this version can read.</exception>
    public LinkReplay LoadReplay(Stream recording)
        => LinkReplay.Load(recording, provider.GetRequiredService<RpcSystemRegistry>(),
            provider.GetRequiredService<ILogger<LinkReplay>>());
}
